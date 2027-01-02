using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace BetterRulesEngine
{
    /// <summary>Fills in $(input) and $(input.Property.Other). A placeholder that cannot be resolved is left as is.</summary>
    internal static class ErrorMessageFormatter
    {
        private static readonly Regex Placeholder = new Regex(@"\$\((.*?)\)", RegexOptions.Compiled);

        // Weak, so that types of assemblies that can be unloaded are not kept.
        private static readonly ConditionalWeakTable<Type, Dictionary<string, PropertyAccessor>> Properties =
            new ConditionalWeakTable<Type, Dictionary<string, PropertyAccessor>>();

        public static string Format(string message, IReadOnlyList<Slot> slots, object?[] frame, bool allowReflection)
        {
            var open = message.IndexOf("$(", StringComparison.Ordinal);
            if (open < 0) return message;

            StringBuilder? sb = null;
            var pos = 0;
            while (open >= 0)
            {
                // Match Regex @"\$\((.*?)\)": '.' does not match '\n'.
                var close = -1;
                for (var i = open + 2; i < message.Length; i++)
                {
                    var c = message[i];
                    if (c == ')')
                    {
                        close = i;
                        break;
                    }

                    if (c == '\n') break;
                }

                if (close < 0)
                {
                    open = message.IndexOf("$(", open + 2, StringComparison.Ordinal);
                    continue;
                }

                sb ??= new StringBuilder(message.Length + 16);
                sb.Append(message, pos, open - pos);
                if (TryResolve(message, open + 2, close, slots, frame, allowReflection, out var formatted))
                {
                    sb.Append(formatted);
                }
                else
                {
                    sb.Append(message, open, close - open + 1);
                }

                pos = close + 1;
                open = pos < message.Length ? message.IndexOf("$(", pos, StringComparison.Ordinal) : -1;
            }

            if (sb == null) return message;
            if (pos < message.Length) sb.Append(message, pos, message.Length - pos);
            return sb.ToString();
        }

        private static bool TryResolve(string message, int start, int end, IReadOnlyList<Slot> slots, object?[] frame,
            bool allowReflection, out string formatted)
        {
            var dot = message.IndexOf('.', start, end - start);
            var rootEnd = dot < 0 ? end : dot;
            if (!TryGetSlotValue(message, start, rootEnd - start, slots, frame, out var value))
            {
                formatted = "";
                return false;
            }

            var hasMemberPath = dot >= 0;
            try
            {
                while (dot >= 0)
                {
                    var segStart = dot + 1;
                    dot = segStart < end ? message.IndexOf('.', segStart, end - segStart) : -1;
                    var segEnd = dot < 0 ? end : dot;
                    var name = message.Substring(segStart, segEnd - segStart);
                    if (!allowReflection && ReflectionGuard.Rejects(value, name))
                    {
                        formatted = "";
                        return false;
                    }

                    if (!TryGetMember(value, name, out value))
                    {
                        formatted = "";
                        return false;
                    }
                }

                if (value == null)
                {
                    formatted = "";
                    return false;
                }

                switch (value)
                {
                    case string s when hasMemberPath:
                        formatted = s;
                        return true;
                    case bool b:
                        formatted = b ? "true" : "false";
                        return true;
                    case int n:
                        formatted = n.ToString(CultureInfo.InvariantCulture);
                        return true;
                    case long l:
                        formatted = l.ToString(CultureInfo.InvariantCulture);
                        return true;
                }

                // As in RulesEngine, values are shown as JSON, except that members which are strings are not quoted.
                var json = JsonSerializer.Serialize(value, value.GetType());
                if (json.Length == 0) // a converter that writes nothing
                {
                    formatted = "";
                    return false;
                }

                formatted = hasMemberPath && json[0] == '"' ? JsonSerializer.Deserialize<string>(json)! : json;
                return true;
            }
            catch (Exception ex) when (ex is JsonException || ex is NotSupportedException || ex is TargetInvocationException)
            {
                formatted = "";
                return false;
            }
        }

        private static bool TryGetSlotValue(string message, int start, int length, IReadOnlyList<Slot> slots, object?[] frame, out object? value)
        {
            for (var i = slots.Count - 1; i >= 0; i--)
            {
                var slot = slots[i];
                if (slot.Name.Length == length && string.CompareOrdinal(message, start, slot.Name, 0, length) == 0)
                {
                    value = frame[slot.Index];
                    return true;
                }
            }

            value = null;
            return false;
        }

        /// <summary>The placeholders of a message, split into the names they consist of.</summary>
        public static IEnumerable<string[]> GetPaths(string message) =>
            Placeholder.Matches(message).Cast<Match>().Select(m => m.Groups[1].Value.Split('.'));

        public static PropertyInfo? FindProperty(Type type, string name) =>
            FindAccessor(type, name)?.Property;

        private static PropertyAccessor? FindAccessor(Type type, string name) =>
            Properties.GetValue(type, GetProperties).TryGetValue(name, out var accessor) ? accessor : null;

        private static Dictionary<string, PropertyAccessor> GetProperties(Type type)
        {
            var properties = new Dictionary<string, PropertyAccessor>();
            foreach (var property in type.GetProperties().Where(p => p.GetIndexParameters().Length == 0))
            {
                var name = property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? property.Name;
                if (!properties.ContainsKey(name)) properties.Add(name, new PropertyAccessor(property));
            }

            return properties;
        }

        private static bool TryGetMember(object? value, string name, out object? member)
        {
            member = null;
            switch (value)
            {
                case null:
                    return false;
                case JsonElement json:
                    if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty(name, out var element)) return false;
                    member = element.ValueKind == JsonValueKind.Null ? (object?)null : element;
                    return true;
                case IDictionary<string, object?> typed:
                    return typed.TryGetValue(name, out member);
                case IDictionary dictionary:
                    if (!dictionary.Contains(name)) return false;
                    member = dictionary[name];
                    return true;
            }

            var accessor = FindAccessor(value.GetType(), name);
            if (accessor == null) return false;
            return accessor.TryGetValue(value, out member);
        }

        private sealed class PropertyAccessor
        {
            private volatile Func<object, object?>? _getter;
            private volatile bool _getterChecked;

            public PropertyAccessor(PropertyInfo property) => Property = property;

            public PropertyInfo Property { get; }

            public bool TryGetValue(object target, out object? value)
            {
                var getter = _getterChecked ? _getter : CompileGetter();
                if (getter == null)
                {
                    value = Property.GetValue(target);
                    return true;
                }

                try
                {
                    value = getter(target);
                    return true;
                }
                catch (Exception)
                {
                    // Compiled getter throws directly rather than wrapping in TargetInvocationException.
                    value = null;
                    return false;
                }
            }

            private Func<object, object?>? CompileGetter()
            {
                var getMethod = Property.GetGetMethod(nonPublic: false);
                if (getMethod == null)
                {
                    _getterChecked = true;
                    return null;
                }

                var param = Expression.Parameter(typeof(object), "target");
                Expression call = getMethod.IsStatic
                    ? Expression.Property(null, Property)
                    : Expression.Property(Expression.Convert(param, Property.DeclaringType!), Property);
                if (call.Type.IsValueType) call = Expression.Convert(call, typeof(object));
                var compiled = Expression.Lambda<Func<object, object?>>(call, param).Compile();
                _getter = compiled;
                _getterChecked = true;
                return compiled;
            }
        }
    }
}
