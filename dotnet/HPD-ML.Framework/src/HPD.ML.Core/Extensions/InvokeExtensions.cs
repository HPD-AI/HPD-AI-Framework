namespace HPD.ML.Core;

using HPD.ML.Abstractions;

public static class InvokeExtensions
{
    extension(IModel model)
    {
        /// <summary>
        /// Asks the model one of the questions that its <see cref="IModel.Contract"/> names. The inputs and the settings
        /// are checked first, and every problem is named at once.
        /// </summary>
        /// <param name="operation">The name of the operation, such as <see cref="ModelContract.Predict"/>.</param>
        /// <param name="rows">Rows with the columns that the operation takes.</param>
        /// <param name="settings">The settings that differ from their defaults.</param>
        /// <exception cref="ArgumentException">There is no such operation, or the rows or settings do not fit it.</exception>
        public IDataHandle Invoke(string operation, IDataHandle rows, Dictionary<string, object>? settings = null)
        {
            ArgumentNullException.ThrowIfNull(rows);
            var (_, values) = Checked(model, operation, rows.Schema, settings);

            if (operation == ModelContract.Predict)
                return model.Transform.Apply(rows);

            // The steps before the one that answers make its columns, as they did in training. A step whose columns are
            // not there is for another question, such as one that changes the label.
            var data = rows;
            foreach (var step in ContractBuilder.Steps(model.Transform))
            {
                if (step is IProvidesOperations provider && provider.OperationNames.Contains(operation))
                    return provider.Invoke(operation, data, values);
                if (step is IRequiresColumns needs
                    && needs.RequiredColumns.All(c => data.Schema.FindByName(c.Name) is not null))
                    data = step.Apply(data);
            }

            throw new InvalidOperationException($"No step of the model answers '{operation}'.");
        }
    }

    /// <summary>The operation asked for and all of its settings, once the columns and settings are known to fit it.</summary>
    internal static (ModelOperation Operation, Dictionary<string, object> Settings) Checked(
        IModel model, string operation, ISchema rows, Dictionary<string, object>? settings)
    {
        var contract = model.Contract ?? throw new InvalidOperationException(
            "The model does not say what it takes, because one of its steps does not say which columns it reads.");
        var asked = contract.Find(operation) ?? throw new ArgumentException(
            $"The model has no operation '{operation}'. It has: {string.Join(", ", contract.Operations.Select(o => o.Name))}.",
            nameof(operation));

        var problems = new List<string>();
        var inputs = asked.Inputs.Columns;
        for (int i = 0; i < inputs.Count; i++)
        {
            var input = inputs[i];
            if (rows.FindByName(input.Name) is not { } column)
                problems.Add($"column '{input.Name}' is missing");
            else if (!Fits(column.Type, input.Type, Kind(asked, input.Name)))
                problems.Add($"column '{input.Name}' holds {Said(column.Type)}, but {Said(input.Type)} is needed");
        }

        var values = asked.Settings.Count == 0 && settings is not { Count: > 0 } ? [] : Settings(asked, settings, problems);
        if (problems.Count > 0)
            throw new ArgumentException($"'{operation}' cannot be asked: {string.Join("; ", problems)}.");
        return (asked, values);
    }

    private static ValueKind? Kind(ModelOperation operation, string column)
    {
        for (int i = 0; i < operation.Details.Count; i++)
            if (operation.Details[i].Column == column)
                return operation.Details[i].Kind;
        return null;
    }

    /// <summary>Whether a value of one type can be given where the model was trained on another.</summary>
    private static bool Fits(IFieldType given, IFieldType trained, ValueKind? kind)
    {
        var type = Element(given);
        if (type == typeof(object))
            return true;
        if (kind == ValueKind.File)
            return type == typeof(string) || type == typeof(byte[]);
        return Group(given) == Group(trained);

        static (bool Several, string Scalar) Group(IFieldType field)
        {
            var clr = Element(field);
            if (clr.IsArray || field.IsVector)
                return (true, Scalar(clr.IsArray ? clr.GetElementType()! : clr));
            return (false, Scalar(clr));
        }

        static string Scalar(Type clr)
            => clr == typeof(string) ? "text"
                : clr == typeof(DateTime) || clr == typeof(DateTimeOffset) ? "time"
                : "numbers";
    }

    private static Type Element(IFieldType field) => Nullable.GetUnderlyingType(field.ClrType) ?? field.ClrType;

    private static string Said(IFieldType field)
        => field.IsVector && !field.ClrType.IsArray ? $"{field.ClrType.Name}[]" : Element(field).Name;

    private static Dictionary<string, object> Settings(
        ModelOperation operation, Dictionary<string, object>? given, List<string> problems)
    {
        var values = operation.Settings.ToDictionary(s => s.Name, s => s.Default);
        foreach (var (name, value) in given ?? [])
        {
            var setting = operation.Settings.FirstOrDefault(s => s.Name == name);
            if (setting is null)
                problems.Add($"there is no setting '{name}'");
            else if (setting.Type == SettingType.YesNo)
            {
                if (value is bool)
                    values[name] = value;
                else
                    problems.Add($"'{name}' must be true or false");
            }
            else if (value is not int number)
                problems.Add($"'{name}' must be a whole number (an int)");
            else if (number < setting.Min || number > setting.Max)
                problems.Add($"'{name}' must be from {setting.Min} to {setting.Max}, not {number}");
            else
                values[name] = number;
        }

        return values;
    }
}
