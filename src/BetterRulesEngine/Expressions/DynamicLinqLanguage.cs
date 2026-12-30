using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Dynamic.Core;
using System.Linq.Dynamic.Core.CustomTypeProviders;
using System.Linq.Dynamic.Core.Parser;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;

namespace BetterRulesEngine
{
    /// <summary>
    /// The language of RulesEngine's LambdaExpression. It uses the same parser with the same settings, so existing
    /// literals keep their exact meaning; only the type lookup tables are shared instead of rebuilt per expression.
    /// </summary>
    public sealed class DynamicLinqLanguage : IExpressionLanguage
    {
        public static readonly DynamicLinqLanguage Instance = new DynamicLinqLanguage();

        private readonly ConditionalWeakTable<TypeSet, ParsingConfig> _configs =
            new ConditionalWeakTable<TypeSet, ParsingConfig>();

        private DynamicLinqLanguage() { }

        public Expression Parse(ExpressionSource source)
        {
            var config = _configs.GetValue(source.Types, CreateConfig);
            try
            {
                var parameters = source.Parameters as ParameterExpression[] ?? source.Parameters.ToArray();
                return Parse(source.Text, parameters, source.ResultType);
            }
            catch (Exception ex)
            {
                throw ParseErrorAnalyzer.Analyze(ex, source, (text, parameters) =>
                    Parse(text, parameters as ParameterExpression[] ?? parameters.ToArray(), null));
            }

            Expression Parse(string text, ParameterExpression[] parameters, Type? resultType) =>
                new ExpressionParser(parameters, text, Array.Empty<object>(), config).Parse(resultType);
        }

        private static ParsingConfig CreateConfig(TypeSet types)
        {
            var config = new ParsingConfig
            {
                CustomTypeProvider = new TypeProvider(types.Types),
                IsCaseSensitive = types.CaseSensitive,
            };
            config.ExpressionPromoter = new CachingPromoter(config);
            return config;
        }

        private sealed class TypeProvider : DefaultDynamicLinqCustomTypeProvider
        {
            private static Tuple<int, HashSet<Type>>? _attributed;
            private readonly HashSet<Type> _types;

            public TypeProvider(IEnumerable<Type> types) : base(ParsingConfig.Default, true)
            {
                var all = new HashSet<Type>(types) { typeof(ExpressionUtils), typeof(Enumerable) };
                var queue = new Queue<Type>(all);
                while (queue.Count > 0)
                {
                    var type = queue.Dequeue();
                    if (type.BaseType != null && all.Add(type.BaseType)) queue.Enqueue(type.BaseType);
                    foreach (var i in type.GetInterfaces())
                    {
                        if (all.Add(i)) queue.Enqueue(i);
                    }
                }

                all.Add(typeof(IEnumerable));
                all.UnionWith(GetAttributedTypes());
                _types = all;
            }

            public override HashSet<Type> GetCustomTypes() => _types;

            /// <summary>
            /// Types marked [DynamicLinqType]. Finding them scans every loaded assembly, so the result is reused
            /// until another assembly is loaded.
            /// </summary>
            private HashSet<Type> GetAttributedTypes()
            {
                var assemblyCount = AppDomain.CurrentDomain.GetAssemblies().Length;
                var cached = _attributed;
                if (cached == null || cached.Item1 != assemblyCount)
                {
                    _attributed = cached = Tuple.Create(assemblyCount, new HashSet<Type>(base.GetCustomTypes()));
                }

                return cached.Item2;
            }
        }
    }
}
