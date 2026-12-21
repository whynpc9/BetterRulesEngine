using System;
using System.Collections.Generic;
using System.Linq.Expressions;

namespace BetterRulesEngine
{
    /// <summary>
    /// Turns expression text into an expression tree. The engine takes care of compiling and caching, so an
    /// implementation only parses. It must be thread-safe and throw when the text is invalid, preferably an
    /// <see cref="ExpressionParseException"/> that says where.
    /// </summary>
    public interface IExpressionLanguage
    {
        Expression Parse(ExpressionSource source);
    }

    public sealed class ExpressionSource
    {
        internal ExpressionSource(string text, IReadOnlyList<ParameterExpression> parameters, Type? resultType, TypeSet types)
        {
            Text = text;
            Parameters = parameters;
            ResultType = resultType;
            Types = types;
        }

        public string Text { get; }

        /// <summary>The visible inputs and params. Reference these instances in the returned tree.</summary>
        public IReadOnlyList<ParameterExpression> Parameters { get; }

        /// <summary>Type the result must have, or null if any type will do.</summary>
        public Type? ResultType { get; }

        /// <summary>Types the expression may use. The instance is shared, so it can serve as a cache key.</summary>
        public TypeSet Types { get; }
    }

    /// <summary>The types expressions may name or call methods on.</summary>
    public sealed class TypeSet
    {
        private TypeSet(HashSet<Type> types, bool caseSensitive)
        {
            Types = types;
            CaseSensitive = caseSensitive;
        }

        public IReadOnlyCollection<Type> Types { get; }
        public bool CaseSensitive { get; }

        internal static TypeSet Create(RuleEngineOptions options, IEnumerable<Type> inputTypes)
        {
            var types = new HashSet<Type>(options.Types);
            if (options.AutoRegisterInputTypes)
            {
                foreach (var type in inputTypes) Collect(type, types);
            }

            return new TypeSet(types, options.CaseSensitive);
        }

        private static void Collect(Type type, HashSet<Type> types)
        {
            if (!types.Add(type)) return;
            if (type.IsArray) Collect(type.GetElementType()!, types);
            if (type.IsGenericType)
            {
                foreach (var argument in type.GetGenericArguments()) Collect(argument, types);
            }
        }
    }
}
