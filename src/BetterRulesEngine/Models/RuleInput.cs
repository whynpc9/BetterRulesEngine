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
        public RuleInput(string name, object? value) : this(name, value, null) { }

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
        public static RuleInput[] Positional(params object?[] values) =>
            values.Select((v, i) => new RuleInput("input" + (i + 1), v)).ToArray();

        public static RuleInput[] From(IEnumerable<KeyValuePair<string, object?>> values) =>
            values.Select(v => new RuleInput(v.Key, v.Value)).ToArray();

        public static implicit operator RuleInput((string Name, object? Value) input) =>
            new RuleInput(input.Name, input.Value);
    }
}
