using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace BetterRulesEngine
{
    /// <summary>Returns the value of Context.Expression.</summary>
    internal sealed class OutputExpressionAction : IRuleAction
    {
        public ValueTask<object?> ExecuteAsync(ActionContext context) =>
            new ValueTask<object?>(context.Evaluate<object?>(context.Arguments.Get<string>("expression")));

        public void Validate(ActionValidationContext context)
        {
            if (context.Arguments.TryGet<string>("expression", out var expression)) context.CheckExpression<object?>(expression);
        }
    }

    /// <summary>
    /// Runs the rule Context.WorkflowName / Context.RuleName and returns its action's output. Context.InputFilter
    /// restricts the inputs passed on, Context.AdditionalInputs adds computed ones.
    /// </summary>
    internal sealed class EvaluateRuleAction : IRuleAction
    {
        // Rules that trigger each other would otherwise end in a stack overflow, which kills the process.
        internal const int MaxDepth = 64;

        public async ValueTask<object?> ExecuteAsync(ActionContext context)
        {
            if (context.Depth >= MaxDepth)
            {
                throw new InvalidOperationException($"EvaluateRule is nested more than {MaxDepth} levels deep. Do these rules trigger each other?");
            }

            var arguments = context.Arguments;
            var result = context.Result;
            var slots = result.Scope.Slots;
            var hasFilter = arguments.TryGet<List<string>>("inputFilter", out var filter);
            var hasAdditional = arguments.TryGet<List<ScopedParam>>("additionalInputs", out var additional);

            RuleInput[] inputs;
            if (!hasFilter && !hasAdditional)
            {
                inputs = new RuleInput[slots.Count];
                for (var i = 0; i < slots.Count; i++)
                {
                    var s = slots[i];
                    inputs[i] = new RuleInput(s.Name, result.Frame[s.Index]);
                }
            }
            else
            {
                var list = new List<RuleInput>(slots.Count + (additional?.Count ?? 0));
                for (var i = 0; i < slots.Count; i++)
                {
                    var s = slots[i];
                    if (hasFilter && !filter!.Contains(s.Name)) continue;
                    list.Add(new RuleInput(s.Name, result.Frame[s.Index]));
                }

                if (hasAdditional)
                {
                    for (var i = 0; i < additional!.Count; i++)
                    {
                        var p = additional[i];
                        list.Add(new RuleInput(p.Name, context.Evaluate<object?>(p.Expression ?? "")));
                    }
                }

                inputs = list.ToArray();
            }

            var chained = await context.Engine.ExecuteRuleAsync(context.Workflows, arguments.Get<string>("workflowName"),
                arguments.Get<string>("ruleName"), inputs, context.Depth + 1, context.CancellationToken).ConfigureAwait(false);

            var error = chained.Exception ?? chained.OutputException;
            if (error != null) throw new InvalidOperationException($"Chained rule `{chained.RuleName}` failed: {error.Message}", error);
            return chained.Output;
        }

        public void Validate(ActionValidationContext context)
        {
            if (!context.Arguments.TryGet<List<ScopedParam>>("additionalInputs", out var additional)) return;
            if (additional.Contains(null!)) throw new ArgumentException("`additionalInputs` contains null.");
            foreach (var input in additional) context.CheckExpression<object?>(input.Expression ?? "");
        }
    }
}
