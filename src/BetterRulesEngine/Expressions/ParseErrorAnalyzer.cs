using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Dynamic.Core.Exceptions;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.RegularExpressions;

namespace BetterRulesEngine
{
    /// <summary>Finds out where a Dynamic LINQ expression is wrong, and which name was probably meant.</summary>
    internal static class ParseErrorAnalyzer
    {
        private const int MaxTypes = 1000;

        // The parser only reports names as part of its messages.
        private static readonly Regex UnknownMember =
            new Regex(@"^No (?:property or field|applicable method) '(?<name>\w+)' exists in type '(?<type>.+)'$");
        // The second form is that of .NET Framework.
        private static readonly Regex UnknownSequenceMethod = new Regex(@"^No (?:generic method '(?<name>\w+)'|method '(?<name>\w+)' exists) on type ");
        private static readonly Regex UnknownRoot = new Regex(@"^(?:Type '(?<name>\w+)[^']*' not found|Unknown identifier '(?<name>\w+)')$");

        private static readonly Regex InvalidIndex = new Regex(@"^(?:No applicable indexer exists|Array index must be|Indexing of multi-dimensional arrays)");

        private static readonly string[] SequenceMethods =
            typeof(Enumerable).GetMethods(BindingFlags.Public | BindingFlags.Static).Select(m => m.Name).Distinct().ToArray();

        public static ExpressionParseException Analyze(Exception error, ExpressionSource source,
            Func<string, IEnumerable<ParameterExpression>, Expression> parse)
        {
            var position = (error as ParseException)?.Position;
            string? suggestion = null;
            Hint? hint = null;
            var hints = new AccessHints(source, parse);
            Match match;
            if ((match = UnknownMember.Match(error.Message)).Success)
            {
                var candidates = GetMembers(source, match.Groups["type"].Value);
                if (position is int start && !FollowsDot(source.Text, start)) candidates = candidates.Concat(GetRootNames(source));
                suggestion = FindClosest(match.Groups["name"].Value, candidates);
                hint = FindHint(() => hints.ForMember(match.Groups["name"].Value, position ?? 0, suggestion));
            }
            else if ((match = UnknownSequenceMethod.Match(error.Message)).Success)
            {
                // The message does not name the type the method was called on.
                position = Locate(source.Text, match.Groups["name"].Value);
                var methods = source.Types.Types.Append(typeof(string)).SelectMany(GetMethodNames);
                suggestion = FindClosest(match.Groups["name"].Value, SequenceMethods.Concat(methods));
                hint = FindHint(() => hints.ForMember(match.Groups["name"].Value, position ?? 0, suggestion));
            }
            else if ((match = UnknownRoot.Match(error.Message)).Success)
            {
                // The reported position is that of the token where the parser gave up.
                position = Locate(source.Text, match.Groups["name"].Value) ?? position;
                suggestion = FindClosest(match.Groups["name"].Value, GetRootNames(source));
                hint = FindHint(() => position is int start && FollowsDot(source.Text, start)
                    ? hints.ForMember(match.Groups["name"].Value, start, null)
                    : hints.ForKey(match.Groups["name"].Value, position ?? 0));
            }
            else if (InvalidIndex.IsMatch(error.Message))
            {
                hint = FindHint(() => hints.ForIndex(position ?? 0));
            }
            else
            {
                hint = FindHint(() => hints.ForUntypedValue(error.Message, position));
            }

            if (suggestion == null && hint == null) hint = FindHint(() => hints.ForSyntax(error.Message, position));
            if (hint != null) suggestion = hint.Suggestion;
            return new ExpressionParseException(error.Message, hint?.Position ?? position, suggestion, error) { Hint = hint?.Text };
        }

        private static Hint? FindHint(Func<Hint?> find)
        {
            try
            {
                return find();
            }
            catch (Exception)
            {
                return null; // must not hide the error itself
            }
        }

        private static bool FollowsDot(string text, int position)
        {
            position = Math.Min(position, text.Length);
            while (position > 0 && char.IsWhiteSpace(text[position - 1])) position--;
            return position > 0 && text[position - 1] == '.';
        }

        /// <summary>Position of a name, or null if it occurs more than once.</summary>
        private static int? Locate(string text, string name)
        {
            var matches = Regex.Matches(text, $@"(?<!\w){Regex.Escape(name)}(?!\w)");
            return matches.Count == 1 ? matches[0].Index : (int?)null;
        }

        private static IEnumerable<string> GetRootNames(ExpressionSource source) =>
            source.Parameters.Select(p => p.Name!)
                .Concat(source.Types.Types.Where(t => !t.IsGenericType).Select(t => t.Name))
                .Concat(new[] { nameof(Math), nameof(Convert), nameof(DateTime), nameof(TimeSpan), nameof(Guid), nameof(String) });

        /// <summary>Members of the types of that name that the inputs lead to.</summary>
        private static IEnumerable<string> GetMembers(ExpressionSource source, string typeName)
        {
            if (typeName.EndsWith("?", StringComparison.Ordinal))
            {
                yield return nameof(Nullable<int>.HasValue);
                yield return nameof(Nullable<int>.Value);
                typeName = typeName.TrimEnd('?');
            }

            var seen = new HashSet<Type>();
            var queue = new Queue<Type>(source.Parameters.Select(p => p.Type).Concat(source.Types.Types));
            while (queue.Count > 0 && seen.Count < MaxTypes)
            {
                var type = queue.Dequeue();
                if (!seen.Add(type)) continue;
                var properties = type.GetProperties();
                var fields = type.GetFields();
                if (type.Name == typeName)
                {
                    // An indexer is not a name that can be written, but the type it returns is still walked below.
                    foreach (var property in properties.Where(p => p.GetIndexParameters().Length == 0)) yield return property.Name;
                    foreach (var field in fields) yield return field.Name;
                    foreach (var method in GetMethodNames(type)) yield return method;
                }

                foreach (var property in properties) queue.Enqueue(property.PropertyType);
                foreach (var field in fields) queue.Enqueue(field.FieldType);
                if (type.IsArray) queue.Enqueue(type.GetElementType()!);
                foreach (var argument in type.GetGenericArguments()) queue.Enqueue(argument);
            }
        }

        private static IEnumerable<string> GetMethodNames(Type type) =>
            type.GetMethods().Where(m => !m.IsSpecialName).Select(m => m.Name);

        /// <summary>The candidate reached with the fewest typing mistakes, if they are few enough.</summary>
        internal static string? FindClosest(string name, IEnumerable<string> candidates)
        {
            string? best = null;
            var bestDistance = Math.Max(1, name.Length / 3) + 1;
            foreach (var candidate in candidates)
            {
                if (candidate == name || Math.Abs(candidate.Length - name.Length) >= bestDistance) continue;
                var distance = GetDistance(name.ToUpperInvariant(), candidate.ToUpperInvariant());
                // A one-letter name that was completely replaced has nothing in common with the original.
                if (distance >= bestDistance || distance >= name.Length) continue;
                best = candidate;
                bestDistance = distance;
            }

            return best;
        }

        /// <summary>Edits to get from one to the other: insert, delete, replace, or swap two neighbours.</summary>
        private static int GetDistance(string a, string b)
        {
            var d = new int[a.Length + 1, b.Length + 1];
            for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
            for (var j = 0; j <= b.Length; j++) d[0, j] = j;
            for (var i = 1; i <= a.Length; i++)
            {
                for (var j = 1; j <= b.Length; j++)
                {
                    var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
                    if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1]) d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
                }
            }

            return d[a.Length, b.Length];
        }
    }
}
