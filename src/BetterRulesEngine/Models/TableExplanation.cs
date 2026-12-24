using System.Collections;
using System.Collections.Generic;

namespace BetterRulesEngine
{
    /// <summary>Whether a row or a cell of a <see cref="DecisionTable"/> matches.</summary>
    public enum MatchStatus
    {
        Matched,
        NotMatched,

        /// <summary>Not looked at, as something before it had decided already. It might match or not.</summary>
        NotEvaluated,

        /// <summary>Invalid, or failed when it was evaluated; see <see cref="CellExplanation.Error"/>.</summary>
        Faulted,
    }

    /// <summary>All rows of a <see cref="DecisionTable"/>, in order, and why each matches or not for some inputs.</summary>
    public sealed class TableExplanation : IReadOnlyList<RowExplanation>
    {
        private readonly RowExplanation[] _rows;

        internal TableExplanation(RowExplanation[] rows) => _rows = rows;

        public int Count => _rows.Length;

        /// <param name="index">From 0, so one less than the row's number.</param>
        public RowExplanation this[int index] => _rows[index];
        public IEnumerator<RowExplanation> GetEnumerator() => ((IEnumerable<RowExplanation>)_rows).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public sealed class RowExplanation
    {
        internal RowExplanation(string row, int rowNumber, MatchStatus status, CellExplanation[] cells)
        {
            Row = row;
            RowNumber = rowNumber;
            Status = status;
            Cells = cells;
        }

        /// <summary>The row's name.</summary>
        public string Row { get; }

        /// <summary>The row's position in the table, from 1.</summary>
        public int RowNumber { get; }

        /// <summary><see cref="MatchStatus.NotEvaluated"/> for the rows below the one at which <see cref="HitPolicy.First"/> stops.</summary>
        public MatchStatus Status { get; }

        /// <summary>
        /// One per input column. The cells after the first that does not match are <see cref="MatchStatus.NotEvaluated"/>.
        /// </summary>
        public IReadOnlyList<CellExplanation> Cells { get; }

        public override string ToString() => $"{DecisionTableRules.Label(Row, RowNumber)}: {Status}";
    }

    public sealed class CellExplanation
    {
        internal CellExplanation(string column, string cell, MatchStatus status, DecisionCellException? error)
        {
            Column = column;
            Cell = cell;
            Status = status;
            Error = error;
        }

        /// <summary>The input expression.</summary>
        public string Column { get; }

        /// <summary>The condition as it was written.</summary>
        public string Cell { get; }

        public MatchStatus Status { get; }

        /// <summary>Why the cell is <see cref="MatchStatus.Faulted"/>, else null.</summary>
        public DecisionCellException? Error { get; }

        public override string ToString() => $"`{Column}`, cell `{Cell}`: {Status}";
    }
}
