using System.Globalization;
using System.Text;

namespace HPD.RealtimeMedia.ProtobufGenerator;

/// <summary>
/// Parses the proto3 language: <c>syntax</c>, <c>package</c>, <c>import</c>, <c>option</c>, messages with
/// nested messages and enums, <c>oneof</c>, <c>map</c>, <c>optional</c>, <c>repeated</c>, <c>reserved</c>, field
/// options, enums with aliases, and services. Options are parsed and ignored except <c>csharp_namespace</c>,
/// <c>deprecated</c>, <c>packed</c>, <c>json_name</c> and <c>allow_alias</c>. Proto2 constructs
/// (<c>required</c>, groups, extensions, defaults) and editions are rejected.
/// </summary>
public sealed class ProtoParser
{
    public const int MaxFieldNumber = 536_870_911;

    private static readonly Dictionary<string, ProtoScalar> Scalars = new(StringComparer.Ordinal)
    {
        ["double"] = ProtoScalar.Double,
        ["float"] = ProtoScalar.Float,
        ["int32"] = ProtoScalar.Int32,
        ["int64"] = ProtoScalar.Int64,
        ["uint32"] = ProtoScalar.UInt32,
        ["uint64"] = ProtoScalar.UInt64,
        ["sint32"] = ProtoScalar.SInt32,
        ["sint64"] = ProtoScalar.SInt64,
        ["fixed32"] = ProtoScalar.Fixed32,
        ["fixed64"] = ProtoScalar.Fixed64,
        ["sfixed32"] = ProtoScalar.SFixed32,
        ["sfixed64"] = ProtoScalar.SFixed64,
        ["bool"] = ProtoScalar.Bool,
        ["string"] = ProtoScalar.String,
        ["bytes"] = ProtoScalar.Bytes,
    };

    private readonly List<ProtoToken> _tokens;
    private readonly ProtoFile _file;
    private int _position;

    private ProtoParser(string source, string path, bool isWellKnown)
    {
        _tokens = ProtoTokenizer.Tokenize(source, path);
        _file = new ProtoFile(path) { IsWellKnown = isWellKnown };
    }

    /// <summary>Parses one file. <paramref name="path"/> is the name other files import it by.</summary>
    public static ProtoFile Parse(string source, string path) => Parse(source, path, isWellKnown: false);

    internal static ProtoFile Parse(string source, string path, bool isWellKnown)
    {
        var parser = new ProtoParser(source, path, isWellKnown);
        parser.ParseFile();
        return parser._file;
    }

    public static bool TryGetScalar(string name, out ProtoScalar scalar) => Scalars.TryGetValue(name, out scalar);

    private ProtoToken Current => _tokens[_position];

    private void ParseFile()
    {
        bool sawSyntax = false;
        bool sawPackage = false;
        bool first = true;
        while (Current.Kind != ProtoTokenKind.End)
        {
            ProtoToken token = Current;
            if (TryConsumeSymbol(";"))
            {
                continue;
            }

            string keyword = ExpectIdentifier();
            switch (keyword)
            {
                case "syntax":
                    if (!first)
                    {
                        throw Error(token, "'syntax' must be the first statement");
                    }

                    ExpectSymbol("=");
                    string syntax = ExpectString();
                    if (syntax != "proto3")
                    {
                        throw Error(token, $"only proto3 is supported, the file declares '{syntax}'");
                    }

                    ExpectSymbol(";");
                    sawSyntax = true;
                    break;
                case "edition":
                    throw Error(token, "editions are not supported; the generator reads proto3");
                case "package":
                    if (sawPackage)
                    {
                        throw Error(token, "more than one 'package' statement");
                    }

                    _file.Package = ParseFullIdentifier();
                    ExpectSymbol(";");
                    sawPackage = true;
                    break;
                case "import":
                    if (Current.Kind == ProtoTokenKind.Identifier && Current.Text is "public" or "weak")
                    {
                        _position++;
                    }

                    _file.Imports.Add(ExpectString());
                    ExpectSymbol(";");
                    break;
                case "option":
                    (string name, object? value) = ParseOptionStatement();
                    if (name == "csharp_namespace")
                    {
                        _file.CSharpNamespace = value as string ?? throw Error(token, "csharp_namespace must be a string");
                    }

                    break;
                case "message":
                    _file.Messages.Add(ParseMessage(token, parent: null));
                    break;
                case "enum":
                    _file.Enums.Add(ParseEnum(token, parent: null));
                    break;
                case "service":
                    _file.Services.Add(ParseService(token));
                    break;
                case "extend":
                    throw Error(token, "'extend' is not supported");
                default:
                    throw Error(token, $"unexpected '{keyword}' at file level");
            }

            first = false;
        }

        if (!sawSyntax)
        {
            throw Error(Current, "the file has no 'syntax = \"proto3\";' statement (proto2 is not supported)");
        }
    }

    private ProtoMessage ParseMessage(ProtoToken start, ProtoMessage? parent)
    {
        ProtoToken nameToken = Current;
        string name = ExpectIdentifier();
        var message = new ProtoMessage(name, _file, parent) { Comment = start.LeadingComment };
        ExpectSymbol("{");
        while (!TryConsumeSymbol("}"))
        {
            ProtoToken token = Current;
            if (token.Kind == ProtoTokenKind.End)
            {
                throw Error(token, $"message '{name}' is not closed");
            }

            if (TryConsumeSymbol(";"))
            {
                continue;
            }

            if (token.Kind == ProtoTokenKind.Symbol && token.Text == ".")
            {
                message.Fields.Add(ParseField(token, message, oneof: null));
                continue;
            }

            if (token.Kind != ProtoTokenKind.Identifier)
            {
                throw Error(token, $"unexpected {token} in message '{name}'");
            }

            switch (token.Text)
            {
                case "message" when Peek(1).Kind == ProtoTokenKind.Identifier:
                    _position++;
                    message.NestedMessages.Add(ParseMessage(token, message));
                    break;
                case "enum" when Peek(1).Kind == ProtoTokenKind.Identifier:
                    _position++;
                    message.NestedEnums.Add(ParseEnum(token, message));
                    break;
                case "oneof" when Peek(1).Kind == ProtoTokenKind.Identifier:
                    _position++;
                    ParseOneof(token, message);
                    break;
                case "option" when Peek(1).Text != "=":
                    _position++;
                    (string optionName, object? optionValue) = ParseOptionStatement();
                    if (optionName == "deprecated" && optionValue is true)
                    {
                        message.Deprecated = true;
                    }

                    break;
                case "reserved" when Peek(1).Text != "=":
                    _position++;
                    ParseReserved(message.ReservedNumbers, message.ReservedNames);
                    break;
                case "extensions" when Peek(1).Text != "=":
                    throw Error(token, "'extensions' is not supported in proto3");
                case "extend" when Peek(1).Text != "=":
                    throw Error(token, "'extend' is not supported");
                case "map" when Peek(1).Text == "<":
                    _position++;
                    message.Fields.Add(ParseMapField(token, message));
                    break;
                default:
                    message.Fields.Add(ParseField(token, message, oneof: null));
                    break;
            }
        }

        Validate(message, nameToken);
        return message;
    }

    private void ParseOneof(ProtoToken start, ProtoMessage message)
    {
        var oneof = new ProtoOneof(ExpectIdentifier()) { Comment = start.LeadingComment };
        ExpectSymbol("{");
        while (!TryConsumeSymbol("}"))
        {
            ProtoToken token = Current;
            if (token.Kind == ProtoTokenKind.End)
            {
                throw Error(token, $"oneof '{oneof.Name}' is not closed");
            }

            if (TryConsumeSymbol(";"))
            {
                continue;
            }

            if (token.Kind == ProtoTokenKind.Identifier && token.Text == "option" && Peek(1).Text != "=")
            {
                _position++;
                ParseOptionStatement();
                continue;
            }

            if (token.Kind == ProtoTokenKind.Identifier && token.Text is "repeated" or "optional" or "required" && Peek(1).Kind == ProtoTokenKind.Identifier && Peek(2).Kind == ProtoTokenKind.Identifier)
            {
                throw Error(token, $"a oneof field cannot be '{token.Text}'");
            }

            if (token.Kind == ProtoTokenKind.Identifier && token.Text == "map" && Peek(1).Text == "<")
            {
                throw Error(token, "a oneof field cannot be a map");
            }

            ProtoField field = ParseField(token, message, oneof);
            oneof.Fields.Add(field);
            message.Fields.Add(field);
        }

        if (oneof.Fields.Count == 0)
        {
            throw Error(start, $"oneof '{oneof.Name}' has no fields");
        }

        message.Oneofs.Add(oneof);
    }

    private ProtoField ParseField(ProtoToken start, ProtoMessage message, ProtoOneof? oneof)
    {
        FieldLabel label = FieldLabel.Implicit;
        if (oneof is null && Current.Kind == ProtoTokenKind.Identifier)
        {
            switch (Current.Text)
            {
                case "repeated" when IsLabelPosition():
                    label = FieldLabel.Repeated;
                    _position++;
                    break;
                case "optional" when IsLabelPosition():
                    label = FieldLabel.Optional;
                    _position++;
                    break;
                case "required" when IsLabelPosition():
                    throw Error(Current, "'required' is not allowed in proto3");
            }
        }

        if (Current.Kind == ProtoTokenKind.Identifier && Current.Text == "group" && Peek(1).Kind == ProtoTokenKind.Identifier && Peek(2).Text == "=")
        {
            throw Error(Current, "groups are not supported");
        }

        ProtoTypeReference type = ParseTypeReference();
        ProtoToken nameToken = Current;
        string name = ExpectIdentifier();
        ExpectSymbol("=");
        int number = ParseFieldNumber();
        var field = new ProtoField(message, name, number, label, type) { Oneof = oneof, Comment = start.LeadingComment };
        ParseFieldOptions(field);
        ProtoToken end = Current;
        ExpectSymbol(";");
        field.Comment = JoinComments(field.Comment, end.TrailingComment);
        if (field.PackedOption is not null && (!field.IsRepeated || (type.IsScalar && !ProtoField.IsPackable(type))))
        {
            throw Error(nameToken, $"[packed] applies only to repeated numeric fields ('{name}')");
        }

        return field;
    }

    // "repeated" or "optional" is a label when a type and a name follow it (it can also be a type or field name).
    private bool IsLabelPosition()
    {
        int offset = 1;
        if (Peek(offset).Text == ".")
        {
            offset++;
        }

        if (Peek(offset).Kind != ProtoTokenKind.Identifier)
        {
            return false;
        }

        offset++;
        while (Peek(offset).Text == "." && Peek(offset + 1).Kind == ProtoTokenKind.Identifier)
        {
            offset += 2;
        }

        if (Peek(offset).Text == "<")
        {
            return true;
        }

        return Peek(offset).Kind == ProtoTokenKind.Identifier;
    }

    private ProtoField ParseMapField(ProtoToken start, ProtoMessage message)
    {
        ExpectSymbol("<");
        ProtoToken keyToken = Current;
        string keyName = ExpectIdentifier();
        if (!Scalars.TryGetValue(keyName, out ProtoScalar key) || key is ProtoScalar.Double or ProtoScalar.Float or ProtoScalar.Bytes)
        {
            throw Error(keyToken, $"'{keyName}' is not a valid map key type");
        }

        ExpectSymbol(",");
        ProtoTypeReference value = ParseTypeReference();
        ExpectSymbol(">");
        ProtoToken nameToken = Current;
        string name = ExpectIdentifier();
        ExpectSymbol("=");
        int number = ParseFieldNumber();
        var field = new ProtoField(message, name, number, FieldLabel.Repeated, value) { MapKey = key, Comment = start.LeadingComment };
        ParseFieldOptions(field);
        ProtoToken end = Current;
        ExpectSymbol(";");
        field.Comment = JoinComments(field.Comment, end.TrailingComment);
        if (field.PackedOption is not null)
        {
            throw Error(nameToken, $"[packed] does not apply to map field '{name}'");
        }

        return field;
    }

    private ProtoTypeReference ParseTypeReference()
    {
        ProtoToken token = Current;
        var builder = new StringBuilder();
        if (TryConsumeSymbol("."))
        {
            builder.Append('.');
        }

        builder.Append(ExpectIdentifier());
        while (Current.Text == "." && Current.Kind == ProtoTokenKind.Symbol)
        {
            _position++;
            builder.Append('.').Append(ExpectIdentifier());
        }

        string name = builder.ToString();
        if (Scalars.TryGetValue(name, out ProtoScalar scalar))
        {
            return ProtoTypeReference.ForScalar(scalar);
        }

        if (name is "map" or "group")
        {
            throw Error(token, $"unexpected '{name}'");
        }

        return ProtoTypeReference.ForName(name);
    }

    private int ParseFieldNumber()
    {
        ProtoToken token = Current;
        long number = ParseInteger();
        if (number is < 1 or > MaxFieldNumber)
        {
            throw Error(token, $"field number {number} is outside 1..{MaxFieldNumber}");
        }

        if (number is >= 19000 and <= 19999)
        {
            throw Error(token, $"field number {number} is reserved for the protobuf implementation");
        }

        return (int)number;
    }

    private void ParseFieldOptions(ProtoField field)
    {
        if (!TryConsumeSymbol("["))
        {
            return;
        }

        do
        {
            ProtoToken token = Current;
            string name = ParseOptionName();
            ExpectSymbol("=");
            object? value = ParseConstant();
            switch (name)
            {
                case "deprecated":
                    field.Deprecated = value as bool? ?? throw Error(token, "deprecated must be true or false");
                    break;
                case "packed":
                    field.PackedOption = value as bool? ?? throw Error(token, "packed must be true or false");
                    break;
                case "json_name":
                    field.JsonNameOption = value as string ?? throw Error(token, "json_name must be a string");
                    break;
                case "default":
                    throw Error(token, "default values are not allowed in proto3");
            }
        }
        while (TryConsumeSymbol(","));

        ExpectSymbol("]");
    }

    private ProtoEnum ParseEnum(ProtoToken start, ProtoMessage? parent)
    {
        ProtoToken nameToken = Current;
        var protoEnum = new ProtoEnum(ExpectIdentifier(), _file, parent) { Comment = start.LeadingComment };
        ExpectSymbol("{");
        while (!TryConsumeSymbol("}"))
        {
            ProtoToken token = Current;
            if (token.Kind == ProtoTokenKind.End)
            {
                throw Error(token, $"enum '{protoEnum.Name}' is not closed");
            }

            if (TryConsumeSymbol(";"))
            {
                continue;
            }

            string name = ExpectIdentifier();
            if (name == "option" && Current.Text != "=")
            {
                (string optionName, object? value) = ParseOptionStatement();
                if (optionName == "allow_alias")
                {
                    protoEnum.AllowAlias = value as bool? ?? throw Error(token, "allow_alias must be true or false");
                }
                else if (optionName == "deprecated" && value is true)
                {
                    protoEnum.Deprecated = true;
                }

                continue;
            }

            if (name == "reserved" && Current.Text != "=")
            {
                ParseReserved(protoEnum.ReservedNumbers, protoEnum.ReservedNames);
                continue;
            }

            ExpectSymbol("=");
            ProtoToken numberToken = Current;
            long number = ParseInteger();
            if (number is < int.MinValue or > int.MaxValue)
            {
                throw Error(numberToken, $"enum value {number} is outside the int32 range");
            }

            var value2 = new ProtoEnumValue(name, (int)number) { Comment = token.LeadingComment };
            if (TryConsumeSymbol("["))
            {
                do
                {
                    string optionName = ParseOptionName();
                    ExpectSymbol("=");
                    object? optionValue = ParseConstant();
                    if (optionName == "deprecated" && optionValue is true)
                    {
                        value2.Deprecated = true;
                    }
                }
                while (TryConsumeSymbol(","));

                ExpectSymbol("]");
            }

            ProtoToken end = Current;
            ExpectSymbol(";");
            value2.Comment = JoinComments(value2.Comment, end.TrailingComment);
            protoEnum.Values.Add(value2);
        }

        ValidateEnum(protoEnum, nameToken);
        return protoEnum;
    }

    private ProtoService ParseService(ProtoToken start)
    {
        string name = ExpectIdentifier();
        var service = new ProtoService(name, _file.Package.Length == 0 ? name : _file.Package + "." + name);
        ExpectSymbol("{");
        while (!TryConsumeSymbol("}"))
        {
            ProtoToken token = Current;
            if (token.Kind == ProtoTokenKind.End)
            {
                throw Error(token, $"service '{name}' is not closed");
            }

            if (TryConsumeSymbol(";"))
            {
                continue;
            }

            string keyword = ExpectIdentifier();
            if (keyword == "option")
            {
                ParseOptionStatement();
                continue;
            }

            if (keyword != "rpc")
            {
                throw Error(token, $"unexpected '{keyword}' in service '{name}'");
            }

            string method = ExpectIdentifier();
            ExpectSymbol("(");
            bool clientStreaming = ConsumeStreamKeyword();
            ProtoTypeReference request = ParseTypeReference();
            ExpectSymbol(")");
            if (ExpectIdentifier() != "returns")
            {
                throw Error(token, $"rpc '{method}' lacks 'returns'");
            }

            ExpectSymbol("(");
            bool serverStreaming = ConsumeStreamKeyword();
            ProtoTypeReference response = ParseTypeReference();
            ExpectSymbol(")");
            if (TryConsumeSymbol("{"))
            {
                while (!TryConsumeSymbol("}"))
                {
                    if (TryConsumeSymbol(";"))
                    {
                        continue;
                    }

                    if (ExpectIdentifier() != "option")
                    {
                        throw Error(token, $"rpc '{method}' body may hold only options");
                    }

                    ParseOptionStatement();
                }
            }
            else
            {
                ExpectSymbol(";");
            }

            service.Methods.Add(new ProtoRpc(method, request, response, clientStreaming, serverStreaming));
        }

        return service;
    }

    private bool ConsumeStreamKeyword()
    {
        if (Current.Kind == ProtoTokenKind.Identifier && Current.Text == "stream" && (Peek(1).Kind == ProtoTokenKind.Identifier || Peek(1).Text == "."))
        {
            _position++;
            return true;
        }

        return false;
    }

    private void ParseReserved(List<(int Start, int End)> numbers, List<string> names)
    {
        if (Current.Kind == ProtoTokenKind.String)
        {
            do
            {
                names.Add(ExpectString());
            }
            while (TryConsumeSymbol(","));
        }
        else if (Current.Kind == ProtoTokenKind.Identifier)
        {
            do
            {
                names.Add(ExpectIdentifier());
            }
            while (TryConsumeSymbol(","));
        }
        else
        {
            do
            {
                ProtoToken token = Current;
                long start = ParseInteger();
                long end = start;
                if (Current.Kind == ProtoTokenKind.Identifier && Current.Text == "to")
                {
                    _position++;
                    if (Current.Kind == ProtoTokenKind.Identifier && Current.Text == "max")
                    {
                        _position++;
                        end = int.MaxValue;
                    }
                    else
                    {
                        end = ParseInteger();
                    }
                }

                if (end < start || start < int.MinValue || end > int.MaxValue)
                {
                    throw Error(token, $"invalid reserved range {start} to {end}");
                }

                numbers.Add(((int)start, (int)end));
            }
            while (TryConsumeSymbol(","));
        }

        ExpectSymbol(";");
    }

    private (string Name, object? Value) ParseOptionStatement()
    {
        string name = ParseOptionName();
        ExpectSymbol("=");
        object? value = ParseConstant();
        ExpectSymbol(";");
        return (name, value);
    }

    private string ParseOptionName()
    {
        var builder = new StringBuilder();
        if (TryConsumeSymbol("("))
        {
            builder.Append('(');
            if (TryConsumeSymbol("."))
            {
                builder.Append('.');
            }

            builder.Append(ParseFullIdentifier());
            ExpectSymbol(")");
            builder.Append(')');
        }
        else
        {
            builder.Append(ExpectIdentifier());
        }

        while (TryConsumeSymbol("."))
        {
            if (TryConsumeSymbol("("))
            {
                builder.Append(".(").Append(ParseFullIdentifier()).Append(')');
                ExpectSymbol(")");
            }
            else
            {
                builder.Append('.').Append(ExpectIdentifier());
            }
        }

        return builder.ToString();
    }

    // Constants: identifiers (true/false/enum names), signed numbers, adjacent strings, and aggregates ({ ... }).
    private object? ParseConstant()
    {
        ProtoToken token = Current;
        if (TryConsumeSymbol("{"))
        {
            int depth = 1;
            while (depth > 0)
            {
                if (Current.Kind == ProtoTokenKind.End)
                {
                    throw Error(token, "unterminated aggregate option value");
                }

                if (Current.Kind == ProtoTokenKind.Symbol && Current.Text == "{")
                {
                    depth++;
                }
                else if (Current.Kind == ProtoTokenKind.Symbol && Current.Text == "}")
                {
                    depth--;
                }

                _position++;
            }

            return null;
        }

        if (token.Kind == ProtoTokenKind.String)
        {
            var builder = new StringBuilder();
            while (Current.Kind == ProtoTokenKind.String)
            {
                builder.Append(Current.Text);
                _position++;
            }

            return builder.ToString();
        }

        if (token.Kind == ProtoTokenKind.Identifier)
        {
            _position++;
            return token.Text switch
            {
                "true" => true,
                "false" => false,
                _ => token.Text,
            };
        }

        bool negative = false;
        if (TryConsumeSymbol("-"))
        {
            negative = true;
        }
        else
        {
            TryConsumeSymbol("+");
        }

        ProtoToken number = Current;
        if (number.Kind == ProtoTokenKind.Integer)
        {
            _position++;
            return (negative ? "-" : "") + number.Text;
        }

        if (number.Kind == ProtoTokenKind.Float || (number.Kind == ProtoTokenKind.Identifier && number.Text is "inf" or "nan"))
        {
            _position++;
            return (negative ? "-" : "") + number.Text;
        }

        throw Error(token, $"expected an option value, found {token}");
    }

    private long ParseInteger()
    {
        ProtoToken token = Current;
        bool negative = TryConsumeSymbol("-");
        ProtoToken number = Current;
        if (number.Kind != ProtoTokenKind.Integer)
        {
            throw Error(number, $"expected an integer, found {number}");
        }

        _position++;
        string text = number.Text;
        ulong magnitude;
        try
        {
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                magnitude = ulong.Parse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            }
            else if (text.Length > 1 && text[0] == '0')
            {
                magnitude = Convert.ToUInt64(text, 8);
            }
            else
            {
                magnitude = ulong.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
            }
        }
        catch (Exception exception) when (exception is FormatException or OverflowException or ArgumentException)
        {
            throw Error(token, $"invalid integer '{text}'");
        }

        if (magnitude > long.MaxValue)
        {
            throw Error(token, $"integer '{text}' is out of range");
        }

        return negative ? -(long)magnitude : (long)magnitude;
    }

    private string ParseFullIdentifier()
    {
        var builder = new StringBuilder(ExpectIdentifier());
        while (Current.Kind == ProtoTokenKind.Symbol && Current.Text == "." && Peek(1).Kind == ProtoTokenKind.Identifier)
        {
            _position++;
            builder.Append('.').Append(ExpectIdentifier());
        }

        return builder.ToString();
    }

    private void Validate(ProtoMessage message, ProtoToken nameToken)
    {
        var numbers = new Dictionary<int, ProtoField>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (ProtoField field in message.Fields)
        {
            if (!numbers.TryAdd(field.Number, field))
            {
                throw Error(nameToken, $"message '{message.Name}': fields '{numbers[field.Number].Name}' and '{field.Name}' share number {field.Number}");
            }

            if (!names.Add(field.Name))
            {
                throw Error(nameToken, $"message '{message.Name}': field name '{field.Name}' is used twice");
            }

            foreach ((int start, int end) in message.ReservedNumbers)
            {
                if (field.Number >= start && field.Number <= end)
                {
                    throw Error(nameToken, $"message '{message.Name}': field '{field.Name}' uses reserved number {field.Number}");
                }
            }

            if (message.ReservedNames.Contains(field.Name, StringComparer.Ordinal))
            {
                throw Error(nameToken, $"message '{message.Name}': field name '{field.Name}' is reserved");
            }
        }

        foreach (ProtoOneof oneof in message.Oneofs)
        {
            if (!names.Add(oneof.Name))
            {
                throw Error(nameToken, $"message '{message.Name}': oneof name '{oneof.Name}' collides with another member");
            }
        }

        var nestedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (string nested in message.NestedMessages.Select(static m => m.Name).Concat(message.NestedEnums.Select(static e => e.Name)))
        {
            if (!nestedNames.Add(nested))
            {
                throw Error(nameToken, $"message '{message.Name}': nested type '{nested}' is declared twice");
            }
        }
    }

    private void ValidateEnum(ProtoEnum protoEnum, ProtoToken nameToken)
    {
        if (protoEnum.Values.Count == 0)
        {
            throw Error(nameToken, $"enum '{protoEnum.Name}' has no values");
        }

        if (protoEnum.Values[0].Number != 0)
        {
            throw Error(nameToken, $"enum '{protoEnum.Name}': the first value must be zero in proto3");
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        var numbers = new HashSet<int>();
        foreach (ProtoEnumValue value in protoEnum.Values)
        {
            if (!names.Add(value.Name))
            {
                throw Error(nameToken, $"enum '{protoEnum.Name}': value '{value.Name}' is declared twice");
            }

            if (!numbers.Add(value.Number) && !protoEnum.AllowAlias)
            {
                throw Error(nameToken, $"enum '{protoEnum.Name}': value '{value.Name}' reuses number {value.Number} without 'option allow_alias = true'");
            }

            foreach ((int start, int end) in protoEnum.ReservedNumbers)
            {
                if (value.Number >= start && value.Number <= end)
                {
                    throw Error(nameToken, $"enum '{protoEnum.Name}': value '{value.Name}' uses reserved number {value.Number}");
                }
            }

            if (protoEnum.ReservedNames.Contains(value.Name, StringComparer.Ordinal))
            {
                throw Error(nameToken, $"enum '{protoEnum.Name}': value name '{value.Name}' is reserved");
            }
        }

        if (protoEnum.AllowAlias && numbers.Count == protoEnum.Values.Count)
        {
            throw Error(nameToken, $"enum '{protoEnum.Name}' sets allow_alias but has no aliases");
        }
    }

    private static string? JoinComments(string? leading, string? trailing) =>
        (leading, trailing) switch
        {
            (null, null) => null,
            (null, _) => trailing,
            (_, null) => leading,
            _ => leading + "\n" + trailing,
        };

    private ProtoToken Peek(int offset) => _tokens[Math.Min(_position + offset, _tokens.Count - 1)];

    private bool TryConsumeSymbol(string symbol)
    {
        if (Current.Kind == ProtoTokenKind.Symbol && Current.Text == symbol)
        {
            _position++;
            return true;
        }

        return false;
    }

    private void ExpectSymbol(string symbol)
    {
        if (!TryConsumeSymbol(symbol))
        {
            throw Error(Current, $"expected '{symbol}', found {Current}");
        }
    }

    private string ExpectIdentifier()
    {
        ProtoToken token = Current;
        if (token.Kind != ProtoTokenKind.Identifier)
        {
            throw Error(token, $"expected an identifier, found {token}");
        }

        _position++;
        return token.Text;
    }

    private string ExpectString()
    {
        ProtoToken token = Current;
        if (token.Kind != ProtoTokenKind.String)
        {
            throw Error(token, $"expected a string, found {token}");
        }

        var builder = new StringBuilder();
        while (Current.Kind == ProtoTokenKind.String)
        {
            builder.Append(Current.Text);
            _position++;
        }

        return builder.ToString();
    }

    private ProtoParseException Error(ProtoToken token, string message) =>
        ProtoTokenizer.Error(_file.Path, token.Line, token.Column, message);
}
