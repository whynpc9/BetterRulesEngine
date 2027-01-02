using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Dynamic.Core;
using System.Linq.Dynamic.Core.CustomTypeProviders;
using System.Linq.Dynamic.Core.Parser;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

namespace BetterRulesEngine
{
    /// <summary>
    /// The language of RulesEngine's LambdaExpression. It uses the same parser with the same settings, so existing
    /// literals keep their exact meaning; only the type lookup tables are shared instead of rebuilt per expression.
    /// </summary>
    public sealed class DynamicLinqLanguage : IExpressionLanguage
    {
        private const int MaxSharedConfigs = 64;

        public static readonly DynamicLinqLanguage Instance = new DynamicLinqLanguage();

        private static readonly MethodInfo? GetLoadContextMethod = typeof(Assembly).Assembly
            .GetType("System.Runtime.Loader.AssemblyLoadContext")?
            .GetMethod("GetLoadContext", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Assembly) }, null);
        private static readonly PropertyInfo? IsCollectibleProperty = GetLoadContextMethod?.ReturnType
            .GetProperty("IsCollectible", BindingFlags.Public | BindingFlags.Instance);

        private readonly ConditionalWeakTable<TypeSet, ParsingConfig> _configs =
            new ConditionalWeakTable<TypeSet, ParsingConfig>();
        private readonly ConcurrentDictionary<TypeSetKey, ParsingConfig> _sharedConfigs =
            new ConcurrentDictionary<TypeSetKey, ParsingConfig>();

        private DynamicLinqLanguage() { }

        public Expression Parse(ExpressionSource source)
        {
            if (!_configs.TryGetValue(source.Types, out var config))
            {
                config = _configs.GetValue(source.Types, GetOrCreateConfig);
            }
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

        private ParsingConfig GetOrCreateConfig(TypeSet types)
        {
            if (TryCreateKey(types, out var key))
            {
                if (_sharedConfigs.TryGetValue(key, out var shared)) return shared;
                if (_sharedConfigs.Count >= MaxSharedConfigs) _sharedConfigs.Clear();
                return _sharedConfigs.GetOrAdd(key, _ => CreateConfig(types));
            }

            return CreateConfig(types);
        }

        private static bool TryCreateKey(TypeSet types, out TypeSetKey key)
        {
            var list = new List<Type>(types.Types.Count);
            foreach (var t in types.Types)
            {
                if (!IsStablyCacheable(t))
                {
                    key = default!;
                    return false;
                }

                list.Add(t);
            }

            list.Sort(static (a, b) => string.CompareOrdinal(a.AssemblyQualifiedName, b.AssemblyQualifiedName));
            key = new TypeSetKey(list.ToArray(), types.CaseSensitive, TypeProvider.AssemblyLoadVersion);
            return true;
        }

        private static bool IsStablyCacheable(Type type)
        {
            if (type.Assembly.IsDynamic) return false;
            if (GetLoadContextMethod != null && IsCollectibleProperty != null)
            {
                var ctx = GetLoadContextMethod.Invoke(null, new object[] { type.Assembly });
                if (ctx != null && (bool)IsCollectibleProperty.GetValue(ctx)!) return false;
            }

            if (type.HasElementType) return IsStablyCacheable(type.GetElementType()!);
            if (type.IsGenericType)
            {
                var args = type.GetGenericArguments();
                for (var i = 0; i < args.Length; i++)
                {
                    if (!IsStablyCacheable(args[i])) return false;
                }
            }

            return true;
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

        private sealed class TypeSetKey : IEquatable<TypeSetKey>
        {
            private readonly Type[] _types;
            private readonly bool _caseSensitive;
            private readonly int _assemblyVersion;
            private readonly int _hashCode;

            public TypeSetKey(Type[] types, bool caseSensitive, int assemblyVersion)
            {
                _types = types;
                _caseSensitive = caseSensitive;
                _assemblyVersion = assemblyVersion;
                unchecked
                {
                    var hash = 17;
                    hash = hash * 31 + (caseSensitive ? 1 : 0);
                    hash = hash * 31 + assemblyVersion;
                    for (var i = 0; i < types.Length; i++) hash = hash * 31 + types[i].GetHashCode();
                    _hashCode = hash;
                }
            }

            public bool Equals(TypeSetKey? other)
            {
                if (ReferenceEquals(this, other)) return true;
                if (other == null || _hashCode != other._hashCode ||
                    _caseSensitive != other._caseSensitive ||
                    _assemblyVersion != other._assemblyVersion ||
                    _types.Length != other._types.Length)
                {
                    return false;
                }

                for (var i = 0; i < _types.Length; i++)
                {
                    if (_types[i] != other._types[i]) return false;
                }

                return true;
            }

            public override bool Equals(object? obj) => Equals(obj as TypeSetKey);
            public override int GetHashCode() => _hashCode;
        }

        private sealed class TypeProvider : DefaultDynamicLinqCustomTypeProvider
        {
            private static int _assemblyLoadVersion;
            private static Tuple<int, HashSet<Type>>? _attributed;
            private readonly HashSet<Type> _types;

            static TypeProvider() =>
                AppDomain.CurrentDomain.AssemblyLoad += (_, _) => Interlocked.Increment(ref _assemblyLoadVersion);

            public static int AssemblyLoadVersion => Volatile.Read(ref _assemblyLoadVersion);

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
                var version = AssemblyLoadVersion;
                var cached = Volatile.Read(ref _attributed);
                if (cached == null || cached.Item1 != version)
                {
                    cached = Tuple.Create(version, new HashSet<Type>(base.GetCustomTypes()));
                    Volatile.Write(ref _attributed, cached);
                }

                return cached.Item2;
            }
        }
    }
}
