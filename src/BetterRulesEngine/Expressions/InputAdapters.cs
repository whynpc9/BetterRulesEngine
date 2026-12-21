using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Dynamic;
using System.Linq;
using System.Linq.Dynamic.Core;
using System.Linq.Expressions;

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
        public static readonly ExpandoAdapter Instance = new ExpandoAdapter();

        private readonly ConcurrentDictionary<Type, DynamicObjectBinder> _binders = new ConcurrentDictionary<Type, DynamicObjectBinder>();

        public bool TryAdapt(object value, [NotNullWhen(true)] out object? adapted)
        {
            adapted = value is ExpandoObject ? Convert(value, GetTypeOf(value)) : null;
            return adapted != null;
        }

        private static Type GetTypeOf(object? value) => value switch
        {
            null => typeof(object),
            ExpandoObject expando => DynamicClassFactory.CreateType(
                expando.Select(p => new DynamicProperty(p.Key, GetMemberType(p.Value))).ToList()),
            _ => value.GetType(),
        };

        // A list is typed by its first element.
        private static Type GetMemberType(object? value) => value is IList list
            ? typeof(List<>).MakeGenericType(list.Count == 0 ? typeof(object) : GetTypeOf(list[0]))
            : GetTypeOf(value);

        private object? Convert(object? value, Type type)
        {
            switch (value)
            {
                case null:
                case DBNull _:
                    return null;
                case ExpandoObject expando:
                    var binder = _binders.GetOrAdd(type, t => new DynamicObjectBinder(t));
                    var result = binder.Create();
                    foreach (var pair in expando)
                    {
                        if (!binder.Setters.TryGetValue(pair.Key, out var property)) continue;
                        var converted = pair.Value is IList list
                            ? ConvertList(list, property.Type)
                            : Convert(pair.Value, property.Type);
                        if (converted != null) property.Set(result, converted);
                    }

                    return result;
                default:
                    return type.IsInstanceOfType(value) ? value : System.Convert.ChangeType(value, type);
            }
        }

        private IList ConvertList(IList source, Type listType)
        {
            var itemType = listType.GetGenericArguments()[0];
            var result = (IList)Activator.CreateInstance(listType)!;
            foreach (var item in source) result.Add(Convert(item, itemType));
            return result;
        }
    }

    /// <summary>Creates instances of a type from <see cref="DynamicClassFactory"/> and sets their properties.</summary>
    internal sealed class DynamicObjectBinder
    {
        public DynamicObjectBinder(Type type)
        {
            Type = type;
            Create = Expression.Lambda<Func<object>>(Expression.New(type)).Compile();
            foreach (var property in type.GetProperties().Where(p => p.CanWrite && p.GetIndexParameters().Length == 0))
            {
                var target = Expression.Parameter(typeof(object));
                var value = Expression.Parameter(typeof(object));
                var assign = Expression.Assign(
                    Expression.Property(Expression.Convert(target, type), property),
                    Expression.Convert(value, property.PropertyType));
                Setters[property.Name] = (property.PropertyType,
                    Expression.Lambda<Action<object, object>>(Expression.Block(typeof(void), assign), target, value).Compile());
            }
        }

        public Type Type { get; }
        public Func<object> Create { get; }

        public Dictionary<string, (Type Type, Action<object, object> Set)> Setters { get; } =
            new Dictionary<string, (Type, Action<object, object>)>();
    }
}
