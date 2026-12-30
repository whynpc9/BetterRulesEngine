using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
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
        private static readonly ConditionalWeakTable<Type, Dictionary<string, PropertyInfo>> Properties =
            new ConditionalWeakTable<Type, Dictionary<string, PropertyInfo>>();

        public static string Format(string message, IReadOnlyDictionary<string, object?> inputs, bool allowReflection) =>
            Placeholder.Replace(message, match =>
            {
                try
                {
                    var path = match.Groups[1].Value.Split('.');
                    if (!inputs.TryGetValue(path[0], out var value)) return match.Value;
                    foreach (var name in path.Skip(1))
                    {
                        if (!allowReflection && ReflectionGuard.Rejects(value, name)) return match.Value;
                        if (!TryGetMember(value, name, out value)) return match.Value;
                    }

                    if (value == null) return match.Value;

                    // As in RulesEngine, values are shown as JSON, except that members which are strings are not quoted.
                    var json = JsonSerializer.Serialize(value, value.GetType());
                    if (json.Length == 0) return match.Value; // a converter that writes nothing
                    return path.Length > 1 && json[0] == '"' ? JsonSerializer.Deserialize<string>(json)! : json;
                }
                catch (Exception ex) when (ex is JsonException || ex is NotSupportedException || ex is TargetInvocationException)
                {
                    return match.Value;
                }
            });

        /// <summary>The placeholders of a message, split into the names they consist of.</summary>
        public static IEnumerable<string[]> GetPaths(string message) =>
            Placeholder.Matches(message).Cast<Match>().Select(m => m.Groups[1].Value.Split('.'));

        public static PropertyInfo? FindProperty(Type type, string name) =>
            Properties.GetValue(type, GetProperties).TryGetValue(name, out var property) ? property : null;

        private static Dictionary<string, PropertyInfo> GetProperties(Type type)
        {
            var properties = new Dictionary<string, PropertyInfo>();
            foreach (var property in type.GetProperties().Where(p => p.GetIndexParameters().Length == 0))
            {
                var name = property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? property.Name;
                if (!properties.ContainsKey(name)) properties.Add(name, property);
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

            var property = FindProperty(value.GetType(), name);
            if (property == null) return false;
            member = property.GetValue(value);
            return true;
        }
    }
}
