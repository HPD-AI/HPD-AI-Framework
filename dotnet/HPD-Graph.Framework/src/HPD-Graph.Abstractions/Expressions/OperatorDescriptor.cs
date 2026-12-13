namespace HPD.Graph.Abstractions.Expressions;

/// <summary>The value types an expression computes. Operand and result types combine them.</summary>
[Flags]
public enum ExpressionTypes
{
    None = 0,
    Null = 1,
    Boolean = 2,
    Number = 4,
    Text = 8,
    DateTime = 16,
    Date = 32,
    Duration = 64,
    List = 128,
    Object = 256,

    /// <summary>Values that order: numbers, text, date-times, dates and durations.</summary>
    Ordered = Number | Text | DateTime | Date | Duration,

    /// <summary>Any value but null.</summary>
    Value = Boolean | Number | Text | DateTime | Date | Duration | List | Object,

    Any = Null | Value
}

/// <summary>The group an operator belongs to, used to order the schema and documentation.</summary>
public enum OperatorCategory
{
    Comparison,
    Logic,
    Text,
    Arithmetic,
    Rounding,
    Power,
    Trigonometry,
    Aggregate,
    List,
    Object,
    Bit,
    Integer,
    Date,
    Conversion,
    Conditional,

    /// <summary>A function a host registered.</summary>
    Function
}

/// <summary>
/// Declares a built-in operator on the <c>const string</c> field holding its name. The attribute is the operator's
/// only declaration: source generators read it from metadata, and <see cref="ExpressionOperators.Descriptors"/> is generated
/// from it.
/// </summary>
[AttributeUsage(AttributeTargets.Field, AllowMultiple = false, Inherited = false)]
public sealed class ExpressionOperatorAttribute : Attribute
{
    /// <summary>The <see cref="MaxArity"/> of an operator that takes any number of operands.</summary>
    public const int Variadic = -1;

    public ExpressionOperatorAttribute(OperatorCategory category, int minArity, int maxArity, ExpressionTypes result)
    {
        Category = category;
        MinArity = minArity;
        MaxArity = maxArity;
        Result = result;
    }

    public OperatorCategory Category { get; }

    /// <summary>The fewest operands, not counting an options object.</summary>
    public int MinArity { get; }

    /// <summary>The most operands, not counting an options object, or <see cref="Variadic"/>.</summary>
    public int MaxArity { get; }

    public ExpressionTypes Result { get; }

    /// <summary>The type of each operand by position; the last applies to every operand after it.</summary>
    public ExpressionTypes[] Operands { get; set; } = [];

    /// <summary>Computed in binary floating point and returned as a finite decimal.</summary>
    public bool Approximate { get; set; }

    /// <summary>A missing path or null operand is a value to it, not a <c>missing_value</c> error.</summary>
    public bool AcceptsMissing { get; set; }

    /// <summary>An infix symbol for descriptions, such as <c>&gt;</c>.</summary>
    public string? Symbol { get; set; }

    /// <summary>
    /// The positions of operands evaluated once per item of the first operand, a list; there <c>${item...}</c> reads
    /// the current item. A position past the last applies to every operand after it.
    /// </summary>
    public int[] PerItem { get; set; } = [];

    /// <summary>
    /// The positions of operands where plain text is a path relative to a value instead of literal text: a field of
    /// each item, or for <c>get</c> a path inside its first operand. The only places a plain string names data.
    /// </summary>
    public int[] Fields { get; set; } = [];

    /// <summary>Field positions that also take a list of field names: <c>["a", "b"]</c>.</summary>
    public int[] FieldLists { get; set; } = [];

    /// <summary>Field positions that also take an object of new names to field names: <c>{"literal": {"to": "from"}}</c>.</summary>
    public int[] FieldRenames { get; set; } = [];

    public string Description { get; set; } = "";
}

/// <summary>An option an operator takes in its options object, the last argument.</summary>
[AttributeUsage(AttributeTargets.Field, AllowMultiple = true, Inherited = false)]
public sealed class ExpressionOptionAttribute : Attribute
{
    public ExpressionOptionAttribute(string name, ExpressionTypes type, string description)
    {
        Name = name;
        Type = type;
        Description = description;
    }

    public string Name { get; }

    public ExpressionTypes Type { get; }

    public string Description { get; }

    /// <summary>The values a text option takes, when it takes a fixed set.</summary>
    public string[] Values { get; set; } = [];

    /// <summary>Several of <see cref="Values"/> may be combined in one comma-separated text: <c>"ignoreCase,multiline"</c>.</summary>
    public bool CommaList { get; set; }
}

/// <summary>What an operand at a field position may be written as, besides an expression evaluated per item.</summary>
[Flags]
public enum FieldShapes
{
    None = 0,

    /// <summary>Text that is a path: <c>"owner.name"</c>.</summary>
    Path = 1,

    /// <summary>A list of paths: <c>["id", "owner.name"]</c>.</summary>
    PathList = 2,

    /// <summary>An object of new names to paths: <c>{"literal": {"who": "owner.name"}}</c>.</summary>
    Renames = 4
}

/// <summary>An operand position where plain text is a path, and the shapes it may be written in.</summary>
public sealed record FieldOperand(int Position, FieldShapes Shapes);

/// <summary>An operator's contract: what it takes and what it returns.</summary>
/// <param name="Name">The key it is written with.</param>
/// <param name="MaxArity">The most operands, or null when it takes any number.</param>
/// <param name="Operands">The type of each operand by position; the last applies to every operand after it.</param>
public sealed record OperatorDescriptor(
    string Name,
    OperatorCategory Category,
    int MinArity,
    int? MaxArity,
    IReadOnlyList<ExpressionTypes> Operands,
    ExpressionTypes Result,
    bool Approximate,
    bool AcceptsMissing,
    string? Symbol,
    string Description,
    IReadOnlyList<OptionDescriptor> Options,
    IReadOnlyList<int> PerItem,
    IReadOnlyList<FieldOperand> Fields)
{
    /// <summary>Whether the operand at <paramref name="position"/> is evaluated once per item.</summary>
    public bool IsPerItem(int position) => PerItem.Contains(position);

    /// <summary>Whether plain text at <paramref name="position"/> is a path rather than literal text.</summary>
    public bool IsField(int position) => FieldShape(position) != FieldShapes.None;

    /// <summary>The shapes a field operand at <paramref name="position"/> may take, or none when it is not a field.</summary>
    public FieldShapes FieldShape(int position) =>
        Fields.FirstOrDefault(field => field.Position == position)?.Shapes ?? FieldShapes.None;

    /// <summary>
    /// Whether the operator returns a boolean, by its declared result type, so it can stand where a condition goes.
    /// </summary>
    public bool ReturnsBoolean => Result == ExpressionTypes.Boolean;

    /// <summary>Whether an options object may follow the operands.</summary>
    public bool HasOptions => Options.Count > 0;

    /// <summary>The type the operand at <paramref name="position"/> must have.</summary>
    public ExpressionTypes OperandType(int position) =>
        Operands.Count == 0 ? ExpressionTypes.Any : Operands[Math.Min(position, Operands.Count - 1)];

    /// <summary>The option named <paramref name="name"/>, if the operator declares it.</summary>
    public OptionDescriptor? Option(string name) => Options.FirstOrDefault(option => option.Name == name);
}

/// <summary>An option of an operator's options object.</summary>
/// <param name="CommaList">Several of <paramref name="Values"/> may be combined in one comma-separated text.</param>
public sealed record OptionDescriptor(
    string Name,
    ExpressionTypes Type,
    string Description,
    IReadOnlyList<string> Values,
    bool CommaList = false);
