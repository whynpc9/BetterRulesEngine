using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Dynamic;
using System.Linq;
using System.Linq.Dynamic.Core;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

namespace BetterRulesEngine
{
    /// <summary>
    /// Converts an input that has no useful static type (a JSON node, a data row...) to one whose members
    /// expressions can access. Must be thread-safe.
    /// </summary>
    public interface IInputAdapter
    {
        bool TryAdapt(object value, [NotNullWhen(true)] out object? adapted);
    }

    /// <summary>Gives an ExpandoObject typed properties, following RulesEngine's conventions.</summary>
    internal sealed class ExpandoAdapter : IInputAdapter
    {
        private const int MaxCacheEntries = 1024;

        public static readonly ExpandoAdapter Instance = new ExpandoAdapter();

        private readonly ConcurrentDictionary<ExpandoShape, CompiledShape> _shapes =
            new ConcurrentDictionary<ExpandoShape, CompiledShape>();
        private readonly ConcurrentDictionary<Type, CompiledShape> _shapesByType =
            new ConcurrentDictionary<Type, CompiledShape>();
        private readonly ConcurrentDictionary<Type, Type> _listTypes =
            new ConcurrentDictionary<Type, Type>();
        private readonly ConcurrentDictionary<Type, ListConverter> _listConverters =
            new ConcurrentDictionary<Type, ListConverter>();

        public bool TryAdapt(object value, [NotNullWhen(true)] out object? adapted)
        {
            if (value is ExpandoObject expando)
            {
                adapted = AdaptRootExpando(expando);
                return true;
            }

            adapted = null;
            return false;
        }

        private object AdaptRootExpando(ExpandoObject expando)
        {
            var dict = (IDictionary<string, object?>)expando;
            var count = dict.Count;
            if (count == 0)
            {
                var emptyShape = GetOrCreateShape(Array.Empty<string>(), Array.Empty<Type>());
                return emptyShape.Binder.CreateAndPopulate(Array.Empty<object?>());
            }

            var names = new string[count];
            var types = new Type[count];
            var values = new object?[count];
            var i = 0;
            var sorted = true;
            string? prev = null;
            foreach (var pair in expando)
            {
                names[i] = pair.Key;
                values[i] = pair.Value;
                types[i] = GetMemberType(pair.Value);
                if (sorted && prev != null && string.CompareOrdinal(prev, pair.Key) > 0) sorted = false;
                prev = pair.Key;
                i++;
            }

            if (!sorted) SortParallel(names, types, values);

            var shape = GetOrCreateShape(names, types);
            var binder = shape.Binder;
            if (binder.PropertyNames.Length == count)
            {
                var propertyTypes = binder.PropertyTypes;
                for (var j = 0; j < count; j++)
                {
                    var raw = values[j];
                    if (raw == null || raw is DBNull)
                    {
                        values[j] = null;
                    }
                    else if (raw is IList list)
                    {
                        values[j] = ConvertList(list, propertyTypes[j]);
                    }
                    else if (raw is ExpandoObject nested)
                    {
                        values[j] = AdaptExpandoToType(nested, propertyTypes[j]);
                    }
                    else
                    {
                        var targetType = propertyTypes[j];
                        if (raw.GetType() != targetType && !targetType.IsInstanceOfType(raw))
                        {
                            values[j] = System.Convert.ChangeType(raw, targetType);
                        }
                    }
                }

                return binder.CreateAndPopulate(values);
            }

            return AdaptExpandoToShape(expando, shape);
        }

        private Type GetTypeOf(object? value)
        {
            switch (value)
            {
                case null:
                    return typeof(object);
                case ExpandoObject expando:
                    return GetOrCreateShapeForExpando(expando).Type;
                default:
                    return value.GetType();
            }
        }

        // A list is typed by its first element.
        private Type GetMemberType(object? value)
        {
            if (value is IList list)
            {
                var itemType = list.Count == 0 ? typeof(object) : GetTypeOf(list[0]);
                return GetListType(itemType);
            }

            return GetTypeOf(value);
        }

        private Type GetListType(Type itemType)
        {
            if (_listTypes.TryGetValue(itemType, out var listType)) return listType;
            if (_listTypes.Count >= MaxCacheEntries) _listTypes.Clear();
            return _listTypes.GetOrAdd(itemType, static t => typeof(List<>).MakeGenericType(t));
        }

        private CompiledShape GetOrCreateShapeForExpando(ExpandoObject expando)
        {
            var dict = (IDictionary<string, object?>)expando;
            var count = dict.Count;
            if (count == 0) return GetOrCreateShape(Array.Empty<string>(), Array.Empty<Type>());

            var names = new string[count];
            var types = new Type[count];
            var i = 0;
            var sorted = true;
            string? prev = null;
            foreach (var pair in expando)
            {
                names[i] = pair.Key;
                types[i] = GetMemberType(pair.Value);
                if (sorted && prev != null && string.CompareOrdinal(prev, pair.Key) > 0) sorted = false;
                prev = pair.Key;
                i++;
            }

            if (!sorted) SortParallel(names, types);
            return GetOrCreateShape(names, types);
        }

        private CompiledShape GetOrCreateShape(string[] names, Type[] types)
        {
            var key = new ExpandoShape(names, types);
            if (_shapes.TryGetValue(key, out var existing)) return existing;

            if (_shapes.Count >= MaxCacheEntries)
            {
                _shapes.Clear();
                _shapesByType.Clear();
            }

            var shape = _shapes.GetOrAdd(key, static k =>
            {
                var props = new List<DynamicProperty>(k.Names.Length);
                for (var i = 0; i < k.Names.Length; i++) props.Add(new DynamicProperty(k.Names[i], k.Types[i]));
                var type = DynamicClassFactory.CreateType(props);
                DynamicObjectBinder.MarkGeneratedType(type);
                return new CompiledShape(type);
            });
            _shapesByType.TryAdd(shape.Type, shape);
            return shape;
        }

        private CompiledShape GetOrCreateShapeForType(Type type)
        {
            if (_shapesByType.TryGetValue(type, out var existing)) return existing;
            if (_shapesByType.Count >= MaxCacheEntries) _shapesByType.Clear();
            return _shapesByType.GetOrAdd(type, static t => new CompiledShape(t));
        }

        private object AdaptExpandoToType(ExpandoObject expando, Type targetType) =>
            AdaptExpandoToShape(expando, GetOrCreateShapeForType(targetType));

        private object AdaptExpandoToShape(ExpandoObject expando, CompiledShape targetShape)
        {
            var binder = targetShape.Binder;
            var propCount = binder.PropertyNames.Length;
            if (propCount == 0) return binder.CreateAndPopulate(Array.Empty<object?>());

            var values = new object?[propCount];
            var indexMap = binder.PropertyIndex;
            var propTypes = binder.PropertyTypes;
            foreach (var pair in expando)
            {
                if (!indexMap.TryGetValue(pair.Key, out var idx)) continue;
                var raw = pair.Value;
                if (raw == null || raw is DBNull) continue;
                values[idx] = raw is IList list
                    ? ConvertList(list, propTypes[idx])
                    : Convert(raw, propTypes[idx]);
            }

            return binder.CreateAndPopulate(values);
        }

        private object? Convert(object? value, Type type)
        {
            switch (value)
            {
                case null:
                case DBNull _:
                    return null;
                case ExpandoObject expando:
                    return AdaptExpandoToType(expando, type);
                default:
                    return value.GetType() == type || type.IsInstanceOfType(value)
                        ? value
                        : System.Convert.ChangeType(value, type);
            }
        }

        private IList ConvertList(IList source, Type listType)
        {
            var converter = GetListConverter(listType);
            var count = source.Count;
            var result = converter.CreateList(count);
            var itemType = converter.ItemType;
            var itemShape = converter.ItemShape;
            for (var i = 0; i < count; i++)
            {
                var item = source[i];
                if (item == null || item is DBNull)
                {
                    result.Add(null);
                }
                else if (item is ExpandoObject nested)
                {
                    result.Add(itemShape != null ? AdaptExpandoToShape(nested, itemShape) : AdaptExpandoToType(nested, itemType));
                }
                else if (item.GetType() == itemType || itemType.IsInstanceOfType(item))
                {
                    result.Add(item);
                }
                else
                {
                    result.Add(System.Convert.ChangeType(item, itemType));
                }
            }

            return result;
        }

        private ListConverter GetListConverter(Type listType)
        {
            if (_listConverters.TryGetValue(listType, out var existing)) return existing;
            if (_listConverters.Count >= MaxCacheEntries) _listConverters.Clear();
            return _listConverters.GetOrAdd(listType, t =>
            {
                var itemType = t.GetGenericArguments()[0];
                var ctor = t.GetConstructor(new[] { typeof(int) })!;
                var cap = Expression.Parameter(typeof(int), "capacity");
                var factory = Expression.Lambda<Func<int, IList>>(
                    Expression.Convert(Expression.New(ctor, cap), typeof(IList)), cap).Compile();
                _shapesByType.TryGetValue(itemType, out var itemShape);
                return new ListConverter(itemType, factory, itemShape);
            });
        }

        private static void SortParallel(string[] names, Type[] types, object?[] values)
        {
            for (var i = 1; i < names.Length; i++)
            {
                var name = names[i];
                var type = types[i];
                var value = values[i];
                var j = i - 1;
                while (j >= 0 && string.CompareOrdinal(names[j], name) > 0)
                {
                    names[j + 1] = names[j];
                    types[j + 1] = types[j];
                    values[j + 1] = values[j];
                    j--;
                }

                names[j + 1] = name;
                types[j + 1] = type;
                values[j + 1] = value;
            }
        }

        private static void SortParallel(string[] names, Type[] types)
        {
            for (var i = 1; i < names.Length; i++)
            {
                var name = names[i];
                var type = types[i];
                var j = i - 1;
                while (j >= 0 && string.CompareOrdinal(names[j], name) > 0)
                {
                    names[j + 1] = names[j];
                    types[j + 1] = types[j];
                    j--;
                }

                names[j + 1] = name;
                types[j + 1] = type;
            }
        }

        private sealed class CompiledShape
        {
            public CompiledShape(Type type)
            {
                Type = type;
                Binder = new DynamicObjectBinder(type);
            }

            public Type Type { get; }
            public DynamicObjectBinder Binder { get; }
        }

        private sealed class ListConverter
        {
            public ListConverter(Type itemType, Func<int, IList> createList, CompiledShape? itemShape)
            {
                ItemType = itemType;
                CreateList = createList;
                ItemShape = itemShape;
            }

            public Type ItemType { get; }
            public Func<int, IList> CreateList { get; }
            public CompiledShape? ItemShape { get; }
        }

        private sealed class ExpandoShape : IEquatable<ExpandoShape>
        {
            private readonly int _hashCode;

            public ExpandoShape(string[] names, Type[] types)
            {
                Names = names;
                Types = types;
                unchecked
                {
                    var hash = 17;
                    for (var i = 0; i < names.Length; i++)
                    {
                        hash = hash * 31 + StringComparer.Ordinal.GetHashCode(names[i]);
                        hash = hash * 31 + types[i].GetHashCode();
                    }

                    _hashCode = hash;
                }
            }

            public string[] Names { get; }
            public Type[] Types { get; }

            public bool Equals(ExpandoShape? other)
            {
                if (ReferenceEquals(this, other)) return true;
                if (other == null || _hashCode != other._hashCode || Names.Length != other.Names.Length) return false;
                for (var i = 0; i < Names.Length; i++)
                {
                    if (Types[i] != other.Types[i] || !string.Equals(Names[i], other.Names[i], StringComparison.Ordinal)) return false;
                }

                return true;
            }

            public override bool Equals(object? obj) => Equals(obj as ExpandoShape);
            public override int GetHashCode() => _hashCode;
        }
    }

    /// <summary>Gives a DataRow typed, nullable properties for the columns of its table.</summary>
    internal sealed class DataRowAdapter : IInputAdapter
    {
        public static readonly DataRowAdapter Instance = new DataRowAdapter();

        // Per table, as an execution may have rows of several. Tables with equal columns share the row type, and so the plans.
        private readonly ConditionalWeakTable<DataTable, Holder> _schemas = new ConditionalWeakTable<DataTable, Holder>();

        public bool TryAdapt(object value, [NotNullWhen(true)] out object? adapted)
        {
            adapted = value is DataRow row ? GetSchema(row.Table).Input("row", row).Value : null;
            return adapted != null;
        }

        private RowSchema GetSchema(DataTable table)
        {
            var holder = _schemas.GetValue(table, _ => new Holder());
            var current = holder.Current;
            if (current == null || !current.Matches(table.Columns)) holder.Current = current = new TableSchema(table);
            return current.Schema;
        }

        private sealed class Holder
        {
            public volatile TableSchema? Current;
        }

        private sealed class TableSchema
        {
            private readonly (string Name, Type Type)[] _columns;

            public TableSchema(DataTable table)
            {
                _columns = table.Columns.Cast<DataColumn>().Select(c => (c.ColumnName, c.DataType)).ToArray();
                Schema = RowSchema.FromTable(table, true);
            }

            public RowSchema Schema { get; }

            /// <summary>False if columns were added, removed or renamed since.</summary>
            public bool Matches(DataColumnCollection columns)
            {
                if (_columns.Length != columns.Count) return false;
                for (var i = 0; i < _columns.Length; i++)
                {
                    var column = columns[i];
                    if (_columns[i].Name != column.ColumnName || _columns[i].Type != column.DataType) return false;
                }

                return true;
            }
        }
    }

    /// <summary>Creates instances of a type from <see cref="DynamicClassFactory"/> and sets their properties.</summary>
    internal sealed class DynamicObjectBinder
    {
        private static readonly ConditionalWeakTable<Type, object> GeneratedTypes =
            new ConditionalWeakTable<Type, object>();
        private static readonly object GeneratedMarker = new object();

        private readonly PropertyInfo[] _properties;
        private Func<object?[], object>? _createAndPopulate;
        private Func<object>? _create;
        private Dictionary<string, (Type Type, Action<object, object> Set)>? _setters;

        public DynamicObjectBinder(Type type)
        {
            Type = type;
            _properties = type.GetProperties()
                .Where(p => p.CanWrite && p.GetIndexParameters().Length == 0)
                .OrderBy(p => p.Name, StringComparer.Ordinal)
                .ToArray();

            var count = _properties.Length;
            var names = new string[count];
            var types = new Type[count];
            var index = new Dictionary<string, int>(count, StringComparer.Ordinal);
            for (var i = 0; i < count; i++)
            {
                names[i] = _properties[i].Name;
                types[i] = _properties[i].PropertyType;
                index[_properties[i].Name] = i;
            }

            PropertyNames = names;
            PropertyTypes = types;
            PropertyIndex = index;
        }

        public Type Type { get; }
        public string[] PropertyNames { get; }
        public Type[] PropertyTypes { get; }
        public Dictionary<string, int> PropertyIndex { get; }

        internal static void MarkGeneratedType(Type type) => GeneratedTypes.GetValue(type, static _ => GeneratedMarker);

        internal static bool IsGeneratedType(Type type) => GeneratedTypes.TryGetValue(type, out _);

        public Func<object> Create => Volatile.Read(ref _create) ?? EnsureCreate();

        public Dictionary<string, (Type Type, Action<object, object> Set)> Setters => Volatile.Read(ref _setters) ?? EnsureSetters();

        public object CreateAndPopulate(object?[] values)
        {
            var fn = Volatile.Read(ref _createAndPopulate) ?? EnsureCreateAndPopulate();
            return fn(values);
        }

        private Func<object> EnsureCreate()
        {
            var compiled = Expression.Lambda<Func<object>>(Expression.Convert(Expression.New(Type), typeof(object))).Compile();
            return Interlocked.CompareExchange(ref _create, compiled, null) ?? compiled;
        }

        private Func<object?[], object> EnsureCreateAndPopulate()
        {
            var compiled = CompileCreateAndPopulate();
            return Interlocked.CompareExchange(ref _createAndPopulate, compiled, null) ?? compiled;
        }

        private Dictionary<string, (Type Type, Action<object, object> Set)> EnsureSetters()
        {
            var built = BuildSetters();
            return Interlocked.CompareExchange(ref _setters, built, null) ?? built;
        }

        private Func<object?[], object> CompileCreateAndPopulate()
        {
            var valuesParam = Expression.Parameter(typeof(object?[]), "values");
            var instanceVar = Expression.Variable(Type, "instance");
            var valVar = Expression.Variable(typeof(object), "val");

            var body = new List<Expression>(_properties.Length * 2 + 2)
            {
                Expression.Assign(instanceVar, Expression.New(Type)),
            };

            for (var i = 0; i < _properties.Length; i++)
            {
                var prop = _properties[i];
                body.Add(Expression.Assign(valVar, Expression.ArrayIndex(valuesParam, Expression.Constant(i))));
                body.Add(Expression.IfThen(
                    Expression.ReferenceNotEqual(valVar, Expression.Constant(null, typeof(object))),
                    Expression.Assign(
                        Expression.Property(instanceVar, prop),
                        Expression.Convert(valVar, prop.PropertyType))));
            }

            body.Add(Expression.Convert(instanceVar, typeof(object)));
            var block = Expression.Block(typeof(object), new[] { instanceVar, valVar }, body);
            return Expression.Lambda<Func<object?[], object>>(block, valuesParam).Compile();
        }

        private Dictionary<string, (Type Type, Action<object, object> Set)> BuildSetters()
        {
            var count = _properties.Length;
            var result = new Dictionary<string, (Type Type, Action<object, object> Set)>(count, StringComparer.Ordinal);
            if (count == 0) return result;

            var targetParam = Expression.Parameter(typeof(object), "target");
            var indexParam = Expression.Parameter(typeof(int), "index");
            var valueParam = Expression.Parameter(typeof(object), "value");
            var typedVar = Expression.Variable(Type, "typed");

            var cases = new SwitchCase[count];
            for (var i = 0; i < count; i++)
            {
                var prop = _properties[i];
                var assign = Expression.Assign(
                    Expression.Property(typedVar, prop),
                    Expression.Convert(valueParam, prop.PropertyType));
                cases[i] = Expression.SwitchCase(Expression.Block(typeof(void), assign), Expression.Constant(i));
            }

            var switchExpr = Expression.Switch(typeof(void), indexParam, Expression.Empty(), null, cases);
            var block = Expression.Block(
                typeof(void),
                new[] { typedVar },
                Expression.Assign(typedVar, Expression.Convert(targetParam, Type)),
                switchExpr);
            var dispatch = Expression.Lambda<Action<object, int, object>>(block, targetParam, indexParam, valueParam).Compile();

            for (var i = 0; i < count; i++)
            {
                var idx = i;
                var prop = _properties[i];
                result[prop.Name] = (prop.PropertyType, (target, value) => dispatch(target, idx, value));
            }

            return result;
        }
    }
}
