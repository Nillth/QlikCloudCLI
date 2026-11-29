using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace QlikCloudCLI.Generator;

/// <summary>Compares enum input contracts without loading or executing SDK code.</summary>
internal static class EnumParameterContract
{
    internal sealed record Shape(Type EnumType, Type ValueType, bool Nullable, bool Collection);

    internal static bool TryShape(Type? type, out Shape shape)
    {
        shape = null!;
        if (type == null) return false;
        bool collection = false;
        if (type.IsArray)
        {
            if (!type.IsSZArray) return false;
            collection = true;
            type = type.GetElementType()!;
        }
        else if (TypeNames.IsSequence(type))
        {
            collection = true;
            type = type.GetGenericArguments()[0];
        }
        Type valueType = type;
        bool nullable = type.IsGenericType && type.GetGenericTypeDefinition().FullName == "System.Nullable`1";
        if (nullable) type = type.GetGenericArguments()[0];
        if (!type.IsEnum) return false;
        shape = new Shape(type, valueType, nullable, collection);
        return true;
    }

    internal static bool Equivalent(Type? first, Type? second)
    {
        if (!TryShape(first, out var left) || !TryShape(second, out var right)
            || left.Nullable != right.Nullable || left.Collection != right.Collection
            || left.EnumType.GetEnumUnderlyingType().FullName != right.EnumType.GetEnumUnderlyingType().FullName
            || !Attributes(left.EnumType).SequenceEqual(Attributes(right.EnumType), StringComparer.Ordinal)) return false;

        FieldInfo[] leftMembers = Members(left.EnumType), rightMembers = Members(right.EnumType);
        // Enum.ToString may select different names for numeric aliases. The SDK
        // uses that name to find the wire value, so aliases cannot be bridged safely.
        if (leftMembers.Select(member => member.GetRawConstantValue()).Distinct().Count() != leftMembers.Length
            || rightMembers.Select(member => member.GetRawConstantValue()).Distinct().Count() != rightMembers.Length) return false;
        return leftMembers.Length == rightMembers.Length && leftMembers.Zip(rightMembers).All(pair =>
            pair.First.Name == pair.Second.Name
            && Equals(pair.First.GetRawConstantValue(), pair.Second.GetRawConstantValue())
            && Attributes(pair.First).SequenceEqual(Attributes(pair.Second), StringComparer.Ordinal));
    }

    private static FieldInfo[] Members(Type type) => type.GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(field => field.IsLiteral).OrderBy(field => field.Name, StringComparer.Ordinal).ToArray();

    // Compare all declaration/member attributes conservatively: this includes
    // Flags, EnumMember wire names, converters and lifecycle metadata. Using
    // CustomAttributeData also works with MetadataLoadContext and never invokes
    // an attribute constructor. Named-argument and attribute order are irrelevant.
    private static IEnumerable<string> Attributes(MemberInfo member) => member.GetCustomAttributesData().Select(attribute => JsonSerializer.Serialize(new
    {
        Type = Identity(attribute.AttributeType),
        ConstructorParameters = attribute.Constructor.GetParameters().Select(parameter => Identity(parameter.ParameterType)).ToArray(),
        Arguments = attribute.ConstructorArguments.Select(Argument).ToArray(),
        NamedArguments = attribute.NamedArguments.OrderBy(argument => argument.MemberName, StringComparer.Ordinal)
            .ThenBy(argument => argument.IsField).Select(argument => new { argument.MemberName, argument.IsField, Value = Argument(argument.TypedValue) }).ToArray()
    })).OrderBy(value => value, StringComparer.Ordinal);

    private static object Argument(CustomAttributeTypedArgument argument) => new
    {
        Type = Identity(argument.ArgumentType),
        Value = argument.Value switch
        {
            null => null,
            Type type => (object)Identity(type),
            IEnumerable<CustomAttributeTypedArgument> values => values.Select(Argument).ToArray(),
            _ => Convert.ToString(argument.Value, CultureInfo.InvariantCulture)
        }
    };

    private static string Identity(Type type) => type.AssemblyQualifiedName ?? type.FullName
        ?? throw new InvalidDataException("Unnamed type in enum metadata.");
}
