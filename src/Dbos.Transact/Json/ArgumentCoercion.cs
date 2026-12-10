using System.Reflection;
using System.Text.Json;

namespace Dbos.Transact.Json;

/// <summary>
/// Coerces a raw <c>object?[]</c> argument array so each element matches the declared
/// parameter type of <paramref name="method"/>. Incompatible types are converted via a
/// STJ JSON round-trip — the same strategy Jackson uses in the Java runtime.
/// </summary>
public static class ArgumentCoercion
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static object?[] Coerce(object?[] args, MethodInfo method)
    {
        var parameters = method.GetParameters();
        if (args.Length != parameters.Length)
        {
            throw new ArgumentException(
                $"Expected {parameters.Length} argument(s) but got {args.Length} for method '{method.Name}'.");
        }

        var coerced = new object?[args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            var targetType = parameters[i].ParameterType;
            try
            {
                coerced[i] = CoerceValue(args[i], targetType);
            }
            catch (Exception ex)
            {
                throw new ArgumentException(
                    $"Cannot convert argument {i} from '{args[i]?.GetType().Name ?? "null"}' to '{targetType.Name}' for method '{method.Name}': {ex.Message}",
                    ex);
            }
        }

        return coerced;
    }

    /// <summary>
    /// <paramref name="value" /> as a <paramref name="targetType" />: as it is when it already is one, or when it is
    /// null and the type takes null (a reference type or a <see cref="Nullable{T}" />), else through the same JSON
    /// round-trip. A portable value decodes to a <see cref="JsonElement" />, for one, and becomes the declared type here.
    /// Throws what the round-trip throws when the value does not fit, and <see cref="ArgumentException" /> for a null
    /// that the type does not take: reflection would pass it on as the type's default, a 0 for an <c>int</c>.
    /// </summary>
    internal static object? CoerceValue(object? value, Type targetType)
    {
        if (value is null)
        {
            if (targetType.IsValueType && Nullable.GetUnderlyingType(targetType) is null)
                throw new ArgumentException($"A null value cannot be a '{targetType.Name}'.");
            return null;
        }
        if (targetType.IsInstanceOfType(value))
            return value;
        var json = JsonSerializer.Serialize(value, Options);
        return JsonSerializer.Deserialize(json, targetType, Options);
    }
}
