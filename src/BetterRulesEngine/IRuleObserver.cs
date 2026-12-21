using System;

namespace BetterRulesEngine
{
    /// <summary>
    /// Is told about every evaluated top-level rule and every executed action, for logs, metrics or traces. Register it with
    /// <see cref="RuleEngineOptions.AddObserver"/>; without observers nothing is measured.
    /// <para>
    /// Calls are made on the thread that runs the rules, so implementations must be fast and thread-safe. An exception
    /// thrown here is not caught, and ends the execution. While a rule runs that was chained with EvaluateRule, it
    /// ends that rule only and becomes the error of the action.
    /// </para>
    /// </summary>
    public interface IRuleObserver
    {
        /// <summary>
        /// A top-level rule was evaluated, whatever its status. Its child rules are in <see cref="RuleResult.Children"/>.
        /// Not called for a rule that throws because of <see cref="RuleEngineOptions.ThrowOnError"/>.
        /// </summary>
        void OnRuleEvaluated(RuleEvent evaluated) { }

        /// <summary>An action of a rule, or of one of its child rules, returned or failed.</summary>
        void OnActionExecuted(RuleEvent executed) { }
    }

    public readonly struct RuleEvent
    {
        internal RuleEvent(string workflowName, RuleResult result, Exception? exception, TimeSpan duration)
        {
            Exception = exception;
            WorkflowName = workflowName;
            Result = result;
            Duration = duration;
        }

        /// <summary>The workflow that was executed. A rule may come from one that is injected into it.</summary>
        public string WorkflowName { get; }

        public RuleResult Result { get; }

        /// <summary>Why the rule could not be evaluated, or the action failed; null if all went well.</summary>
        public Exception? Exception { get; }

        /// <summary>Includes the time to compile expressions, on first use.</summary>
        public TimeSpan Duration { get; }
    }

    /// <summary>Measures and reports to all observers.</summary>
    internal static class Observers
    {
        public static long GetTimestamp(IRuleObserver[] observers) => observers.Length == 0 ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();

        public static void RuleEvaluated(IRuleObserver[] observers, string workflowName, RuleResult result, long started)
        {
            if (observers.Length == 0) return;
            var evaluated = new RuleEvent(workflowName, result, result.Exception, GetElapsed(started));
            foreach (var observer in observers) observer.OnRuleEvaluated(evaluated);
        }

        public static void ActionExecuted(IRuleObserver[] observers, string workflowName, RuleResult result, Exception? error, long started)
        {
            if (observers.Length == 0) return;
            var executed = new RuleEvent(workflowName, result, error, GetElapsed(started));
            foreach (var observer in observers) observer.OnActionExecuted(executed);
        }

        private static TimeSpan GetElapsed(long started) => TimeSpan.FromSeconds(
            (System.Diagnostics.Stopwatch.GetTimestamp() - started) / (double)System.Diagnostics.Stopwatch.Frequency);
    }
}
