using System;
using System.Threading.Tasks;

namespace BetterRulesEngine
{
    /// <summary>
    /// Work to do once a rule passed or failed. Register it with <see cref="RuleEngineOptions.AddAction(string, IRuleAction)"/>.
    /// One instance serves all executions, so it must be thread-safe.
    /// </summary>
    public interface IRuleAction
    {
        /// <summary>Returns the value for <see cref="RuleResult.Output"/>.</summary>
        ValueTask<object?> ExecuteAsync(ActionContext context);

        /// <summary>
        /// Checks the configuration for <see cref="RuleEngine.Validate"/>, and names the expressions whose references
        /// <see cref="RuleEngine.GetRuleReferences"/> reports. Optional, except on
        /// netstandard2.0, which has no default implementations: leave it empty there.
        /// </summary>
#if NETSTANDARD2_0
        void Validate(ActionValidationContext context);
#else
        void Validate(ActionValidationContext context) { }
#endif
    }

    internal sealed class DelegateAction : IRuleAction
    {
        private readonly Func<ActionContext, ValueTask<object?>> _execute;
        public DelegateAction(Func<ActionContext, ValueTask<object?>> execute) => _execute = execute;
        public ValueTask<object?> ExecuteAsync(ActionContext context) => _execute(context);
        public void Validate(ActionValidationContext context) { }
    }
}
