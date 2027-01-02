using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterRulesEngine
{
    /// <summary>
    /// A named value passed to rules. Converts implicitly from a tuple:
    /// <c>engine.Evaluate("Discount", ("customer", customer), ("order", order))</c>.
    /// </summary>
    public readonly struct RuleInput
    {
        private static readonly string[] PositionalNames =
        {
            "input1", "input2", "input3", "input4", "input5", "input6", "input7", "input8",
            "input9", "input10", "input11", "input12", "input13", "input14", "input15", "input16",
        };

        public RuleInput(string name, object? value)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("An input needs a name.", nameof(name));
            Name = name;
            Value = value;
            DeclaredType = null;
        }

        private RuleInput(string name, object? value, Type? declaredType)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("An input needs a name.", nameof(name));
            Name = name;
            Value = value;
            DeclaredType = declaredType == typeof(object) ? null : declaredType;
        }

        public string Name { get; }
        public object? Value { get; }

        /// <summary>The type expressions see. When null, the runtime type of <see cref="Value"/> is used.</summary>
        public Type? DeclaredType { get; }

        /// <summary>
        /// Fixes the type expressions see to <typeparamref name="T"/>. Use it when the value may be null, or when its
        /// concrete type varies (list, array, LINQ iterator...) and should not cause a recompilation each time.
        /// </summary>
        public static RuleInput Of<T>(string name, T value) => new RuleInput(name, value, typeof(T));

        /// <summary>
        /// Lets expressions see the runtime type of the value, or <typeparamref name="T"/> if it is null, as RulesEngine's
        /// RuleParameter.Create does. Prefer <see cref="Of{T}"/> if the concrete type varies, as rules are compiled again
        /// for each. An expression that uses a member only a derived type has is invalid when the value is null.
        /// </summary>
        public static RuleInput Create<T>(string name, T? value) =>
            value is null ? OfType(name, typeof(T)) : new RuleInput(name, value);

        /// <summary>Describes an input without a value, for <see cref="RuleEngine.Validate"/>.</summary>
        public static RuleInput OfType(string name, Type type) =>
            new RuleInput(name, null, type ?? throw new ArgumentNullException(nameof(type)));

        /// <summary>Names values input1, input2, ... as RulesEngine does for unnamed inputs.</summary>
        public static RuleInput[] Positional(params object?[] values)
        {
            if (values == null) throw new ArgumentNullException(nameof(values));
            var count = values.Length;
            if (count == 0) return Array.Empty<RuleInput>();
            var result = new RuleInput[count];
            var cached = PositionalNames;
            for (var i = 0; i < count; i++)
            {
                var name = i < cached.Length ? cached[i] : "input" + (i + 1);
                result[i] = new RuleInput(name, values[i]);
            }

            return result;
        }

        public static RuleInput[] From(IEnumerable<KeyValuePair<string, object?>> values)
        {
            if (values == null) throw new ArgumentNullException(nameof(values));
            if (values is Dictionary<string, object?> dict)
            {
                var count = dict.Count;
                if (count == 0) return Array.Empty<RuleInput>();
                var result = new RuleInput[count];
                var i = 0;
                foreach (var kv in dict) result[i++] = new RuleInput(kv.Key, kv.Value);
                return result;
            }

            if (values is ICollection<KeyValuePair<string, object?>> col)
            {
                var count = col.Count;
                if (count == 0) return Array.Empty<RuleInput>();
                var result = new RuleInput[count];
                var i = 0;
                foreach (var kv in col) result[i++] = new RuleInput(kv.Key, kv.Value);
                return result;
            }

            if (values is IReadOnlyCollection<KeyValuePair<string, object?>> roCol)
            {
                var count = roCol.Count;
                if (count == 0) return Array.Empty<RuleInput>();
                var result = new RuleInput[count];
                var i = 0;
                foreach (var kv in roCol) result[i++] = new RuleInput(kv.Key, kv.Value);
                return result;
            }

            List<RuleInput>? list = null;
            foreach (var kv in values)
            {
                list ??= new List<RuleInput>();
                list.Add(new RuleInput(kv.Key, kv.Value));
            }

            return list == null ? Array.Empty<RuleInput>() : list.ToArray();
        }

        public static implicit operator RuleInput((string Name, object? Value) input) =>
            new RuleInput(input.Name, input.Value);
    }
}
