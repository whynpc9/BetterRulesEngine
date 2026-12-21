using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BetterRulesEngine
{
    /// <summary>
    /// A list of rules to run together, without naming a workflow. Thread-safe; keep it as long as the rules are valid.
    /// <code>
    /// var rules = new RuleSet(rows.Select(r => new Rule(r.Name, r.Condition) { Message = r.Message }));
    /// foreach (var hit in rules.Evaluate(("order", order)).Passed) Console.WriteLine(hit.Message);
    /// </code>
    /// </summary>
    public sealed class RuleSet
    {
        private const string Name = "RuleSet";

        /// <exception cref="WorkflowValidationException">A rule is invalid.</exception>
        public RuleSet(IEnumerable<Rule> rules, RuleEngineOptions? options = null)
        {
            var list = (rules ?? throw new ArgumentNullException(nameof(rules))).ToList();
            Engine = new RuleEngine(options);
            IsEmpty = list.Count == 0;
            if (!IsEmpty) Engine.AddWorkflow(new Workflow { WorkflowName = Name, Rules = list });
        }

        /// <summary>The underlying engine, for single expressions and templates.</summary>
        public RuleEngine Engine { get; }

        /// <summary>True if there are no rules. Evaluating an empty set is fine and gives no results.</summary>
        public bool IsEmpty { get; }

        /// <inheritdoc cref="RuleEngine.Evaluate(string, RuleInput[])"/>
        public WorkflowResult Evaluate(params RuleInput[] inputs) => Evaluate(inputs, CancellationToken.None);

        /// <inheritdoc cref="RuleEngine.Evaluate(string, RuleInput[], CancellationToken)"/>
        public WorkflowResult Evaluate(RuleInput[] inputs, CancellationToken cancellationToken) =>
            IsEmpty ? new WorkflowResult(Name, Array.Empty<RuleResult>()) : Engine.Evaluate(Name, inputs, cancellationToken);

        /// <inheritdoc cref="RuleEngine.ExecuteAsync(string, RuleInput[])"/>
        public ValueTask<WorkflowResult> ExecuteAsync(params RuleInput[] inputs) => ExecuteAsync(inputs, CancellationToken.None);

        /// <inheritdoc cref="RuleEngine.ExecuteAsync(string, RuleInput[], CancellationToken)"/>
        public ValueTask<WorkflowResult> ExecuteAsync(RuleInput[] inputs, CancellationToken cancellationToken) =>
            IsEmpty ? new ValueTask<WorkflowResult>(Evaluate(inputs)) : Engine.ExecuteAsync(Name, inputs, cancellationToken);

        /// <inheritdoc cref="RuleEngine.Validate"/>
        public IReadOnlyList<RuleException> Validate(params RuleInput[] inputs) =>
            IsEmpty ? Array.Empty<RuleException>() : Engine.Validate(Name, inputs);

        /// <inheritdoc cref="RuleEngine.GetRuleReferences"/>
        public IReadOnlyList<RuleReferences> GetRuleReferences(params RuleInput[] inputs) =>
            IsEmpty ? Array.Empty<RuleReferences>() : Engine.GetRuleReferences(Name, inputs);
    }
}
