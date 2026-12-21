using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace BetterRulesEngine
{
    /// <summary>Fills in $(input) and $(input.Property.Other). A placeholder that cannot be resolved is left as is.</summary>
    internal static class ErrorMessageFormatter
    {
        private static readonly Regex Placeholder = new Regex(@"\$\((.*?)\)", RegexOptions.Compiled);

        public static string Format(string message, IReadOnlyDictionary<string, object?> inputs) =>
            Placeholder.Replace(message, match =>
            {
                try
                {
                    var path = match.Groups[1].Value.Split('.');
                    if (!inputs.TryGetValue(path[0], out var value)) return match.Value;
                    foreach (var name in path.Skip(1))
                    {
                        if (!TryGetMember(value, name, out value)) return match.Value;
                    }

                    if (value == null) return match.Value;

                    // As in RulesEngine, values are shown as JSON, except that members which are strings are not quoted.
                    var json = JsonSerializer.SerializeToElement(value, value.GetType());
                    return path.Length > 1 && json.ValueKind == JsonValueKind.String ? json.GetString()! : json.GetRawText();
                }
                catch (Exception ex) when (ex is JsonException || ex is NotSupportedException || ex is TargetInvocationException)
                {
                    return match.Value;
                }
            });

        /// <summary>The placeholders of a message, split into the names they consist of.</summary>
        public static IEnumerable<string[]> GetPaths(string message) =>
            Placeholder.Matches(message).Cast<Match>().Select(m => m.Groups[1].Value.Split('.'));

        public static PropertyInfo? FindProperty(Type type, string name) => type.GetProperties().FirstOrDefault(p =>
            p.GetIndexParameters().Length == 0 && (p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? p.Name) == name);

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
