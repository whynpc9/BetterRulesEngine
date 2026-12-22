using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;

namespace BetterRulesEngine
{
    /// <summary>
    /// The columns of rows given to rules, which expressions then use as typed members: <c>order.Total > 100</c>.
    /// As the types are fixed, rules are compiled only once, whichever columns happen to be null. Keep the instance.
    /// <code>
    /// var schema = new RowSchema(("Number", typeof(string)), ("Total", typeof(decimal?)));
    /// rules.Evaluate(schema.Input("order", dataRow));
    /// </code>
    /// </summary>
    public sealed class RowSchema
    {
        private readonly Column[] _columns;
        private readonly HashSet<string> _names;
        private readonly DynamicObjectBinder _binder;
        private readonly Action<object, object>[] _setters; // by column

        /// <param name="columns">Use a nullable type, such as decimal?, for a column that can be null.</param>
        public RowSchema(params (string Name, Type Type)[] columns)
            : this((columns ?? throw new ArgumentNullException(nameof(columns))).Select(c => new Column(c.Name, c.Type, !IsNullable(c.Type))).ToArray()) { }

        private RowSchema(Column[] columns)
        {
            if (columns.Length == 0) throw new ArgumentException("A schema needs columns.", nameof(columns));
            _names = new HashSet<string>();
            foreach (var column in columns)
            {
                if (!_names.Add(column.Name)) throw new ArgumentException($"Column `{column.Name}` is given more than once.", nameof(columns));
            }

            _columns = columns;
            _binder = RowType.GetBinder(columns.Select(c => c.Name).ToArray(), columns.Select(c => c.Type).ToArray());
            _setters = columns.Select(c => _binder.Setters[c.Name].Set).ToArray();
        }

        /// <summary>Takes the columns of a table. Those that allow DBNull get a nullable type.</summary>
        public static RowSchema FromTable(DataTable table) => FromTable(table, false);

        /// <summary>Takes the columns of a table, whose AllowDBNull may be wrong if it was not made from a database schema.</summary>
        /// <param name="table">The table. Only its columns are used.</param>
        /// <param name="allColumnsNullable">
        /// True to let every column be null or missing, and give it a nullable type; false to go by its AllowDBNull.
        /// </param>
        public static RowSchema FromTable(DataTable table, bool allColumnsNullable) => new RowSchema(table.Columns.Cast<DataColumn>().Select(c =>
        {
            var nullable = allColumnsNullable || c.AllowDBNull;
            return new Column(c.ColumnName, nullable && !IsNullable(c.DataType) ? typeof(Nullable<>).MakeGenericType(c.DataType) : c.DataType, !nullable);
        }).ToArray());

        /// <summary>An input holding the row's values, converted to the column types. Other columns are ignored.</summary>
        /// <exception cref="ArgumentException">A required value is missing or null, or a value cannot be converted.</exception>
        public RuleInput Input(string name, DataRow row)
        {
            var result = _binder.Create();
            var tableColumns = row.Table.Columns;
            var columns = _columns;
            var setters = _setters;
            for (var i = 0; i < columns.Length; i++)
            {
                var column = columns[i];
                var idx = tableColumns.IndexOf(column.Name);
                var value = idx >= 0 ? row[idx] : null;
                if (value != null && !(value is DBNull)) setters[i](result, Convert(column, value));
                else if (column.Required) throw new ArgumentException($"Column `{column.Name}` has no value. Use a nullable type if it is optional.");
            }

            return new RuleInput(name, result);
        }

        /// <inheritdoc cref="Input(string, DataRow)"/>
        public RuleInput Input(string name, IEnumerable<KeyValuePair<string, object?>> row)
        {
            if (row == null) throw new ArgumentNullException(nameof(row));
            var values = row as IReadOnlyDictionary<string, object?>;
            if (values == null)
            {
                var known = new Dictionary<string, object?>(_columns.Length);
                foreach (var pair in row)
                {
                    if (_names.Contains(pair.Key)) known[pair.Key] = pair.Value;
                }

                values = known;
            }

            var result = _binder.Create();
            var columns = _columns;
            var setters = _setters;
            for (var i = 0; i < columns.Length; i++)
            {
                var column = columns[i];
                var value = values.TryGetValue(column.Name, out var found) ? found : null;
                if (value != null && !(value is DBNull)) setters[i](result, Convert(column, value));
                else if (column.Required) throw new ArgumentException($"Column `{column.Name}` has no value. Use a nullable type if it is optional.");
            }

            return new RuleInput(name, result);
        }

        /// <summary>The input without values, for <see cref="RuleEngine.Validate"/>.</summary>
        public RuleInput InputType(string name) => RuleInput.OfType(name, _binder.Type);

        private static object Convert(Column column, object value)
        {
            var target = column.UnderlyingType;
            if (target.IsInstanceOfType(value)) return value;
            try
            {
                if (!column.IsEnum) return System.Convert.ChangeType(value, target, CultureInfo.InvariantCulture);
                return value is string text
                    ? Enum.Parse(target, text, true)
                    : Enum.ToObject(target, System.Convert.ChangeType(value, column.EnumUnderlyingType!, CultureInfo.InvariantCulture));
            }
            catch (Exception ex) when (ex is InvalidCastException || ex is FormatException || ex is OverflowException || ex is ArgumentException)
            {
                throw new ArgumentException($"Column `{column.Name}`: cannot convert `{value}` to {target.Name}.", ex);
            }
        }

        private static bool IsNullable(Type type) => !type.IsValueType || Nullable.GetUnderlyingType(type) != null;

        private sealed class Column
        {
            public Column(string name, Type type, bool required)
            {
                Name = string.IsNullOrWhiteSpace(name) ? throw new ArgumentException("A column needs a name.") : name;
                Type = type ?? throw new ArgumentException($"Column `{name}` needs a type.");
                Required = required;
                UnderlyingType = Nullable.GetUnderlyingType(type) ?? type;
                IsEnum = UnderlyingType.IsEnum;
                if (IsEnum) EnumUnderlyingType = Enum.GetUnderlyingType(UnderlyingType);
            }

            public string Name { get; }
            public Type Type { get; }
            public bool Required { get; }
            public Type UnderlyingType { get; }
            public bool IsEnum { get; }
            public Type? EnumUnderlyingType { get; }
        }

        /// <summary>
        /// Generates a plain class per set of columns. Dynamic LINQ's own classes would not do: they have an indexer to
        /// which the parser falls back, so that a misspelled column is not an error but null.
        /// </summary>
        private static class RowType
        {
            private static readonly ModuleBuilder Module = AssemblyBuilder
                .DefineDynamicAssembly(new AssemblyName("BetterRulesEngine.Rows"), AssemblyBuilderAccess.Run).DefineDynamicModule("Rows");

            private static readonly ConcurrentDictionary<InputShape, Lazy<DynamicObjectBinder>> Binders =
                new ConcurrentDictionary<InputShape, Lazy<DynamicObjectBinder>>();

            private static int _count;

            /// <summary>Equal schemas share a type, so rules are not compiled again if an application creates several.</summary>
            public static DynamicObjectBinder GetBinder(string[] names, Type[] types) => Binders.GetOrAdd(new InputShape(names, types),
                _ => new Lazy<DynamicObjectBinder>(() => new DynamicObjectBinder(Create(names, types)))).Value;

            private static Type Create(string[] names, Type[] types)
            {
                lock (Module)
                {
                    var type = Module.DefineType("Row" + ++_count, TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Sealed);
                    for (var i = 0; i < names.Length; i++) AddProperty(type, names[i], types[i]);
                    return type.CreateTypeInfo()!.AsType();
                }
            }

            private static void AddProperty(TypeBuilder type, string name, Type propertyType)
            {
                const MethodAttributes Accessor = MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig;
                var field = type.DefineField("_" + name, propertyType, FieldAttributes.Private);
                var property = type.DefineProperty(name, PropertyAttributes.None, propertyType, null);

                var getter = type.DefineMethod("get_" + name, Accessor, propertyType, Type.EmptyTypes);
                var il = getter.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, field);
                il.Emit(OpCodes.Ret);
                property.SetGetMethod(getter);

                var setter = type.DefineMethod("set_" + name, Accessor, typeof(void), new[] { propertyType });
                il = setter.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Stfld, field);
                il.Emit(OpCodes.Ret);
                property.SetSetMethod(setter);
            }
        }
    }
}
