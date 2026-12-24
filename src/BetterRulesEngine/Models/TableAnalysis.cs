using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterRulesEngine
{
    public enum TableFindingKind
    {
        /// <summary>A row that never applies: rows above it match whenever it does, or its own conditions contradict each other.</summary>
        Unreachable,

        /// <summary>
        /// Two rows that match the same values. With <see cref="HitPolicy.First"/> it is not reported if the lower row matches
        /// whatever the upper one does, as an exception above a more general row is how such tables are written.
        /// </summary>
        Overlap,

        /// <summary>Values for which no row matches.</summary>
        Gap,

        /// <summary>Something that could not be analyzed, so there may be more to find.</summary>
        Inconclusive,
    }

    /// <summary>What <see cref="RuleEngine.AnalyzeTable(string, IReadOnlyDictionary{string, string}, RuleInput[])"/> found.</summary>
    public sealed class TableAnalysis
    {
        internal TableAnalysis(IReadOnlyList<TableFinding> findings) => Findings = findings;

        /// <summary>Ordered by kind, then by row.</summary>
        public IReadOnlyList<TableFinding> Findings { get; }

        /// <summary>
        /// True if the whole table could be analyzed, so that what is not in <see cref="Findings"/> does not exist. If false,
        /// the findings are still right, but there may be more.
        /// </summary>
        public bool IsConclusive => Findings.All(f => f.Kind != TableFindingKind.Inconclusive);
    }

    public sealed class TableFinding
    {
        internal TableFinding(TableFindingKind kind, string message, IReadOnlyList<int>? rowNumbers = null, string? column = null,
            IReadOnlyDictionary<string, object?>? example = null)
        {
            Kind = kind;
            Message = message;
            RowNumbers = rowNumbers ?? Array.Empty<int>();
            Column = column;
            Example = example ?? new Dictionary<string, object?>();
        }

        public TableFindingKind Kind { get; }

        /// <summary>A sentence for the table's author. It contains the values of <see cref="Example"/>.</summary>
        public string Message { get; }

        /// <summary>The rows it is about, from 1. Empty for a <see cref="TableFindingKind.Gap"/>.</summary>
        public IReadOnlyList<int> RowNumbers { get; }

        /// <summary>The input expression that could not be analyzed, if that is what the finding is about.</summary>
        public string? Column { get; }

        /// <summary>
        /// For a gap or an overlap, values by input expression for which it occurs. Inputs that are not listed do not matter.
        /// </summary>
        public IReadOnlyDictionary<string, object?> Example { get; }

        public override string ToString() => $"{Kind}: {Message}";
    }
}
