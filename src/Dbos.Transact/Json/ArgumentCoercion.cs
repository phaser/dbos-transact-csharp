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
                    $"Cannot convert argument {i} from '{args[i]!.GetType().Name}' to '{targetType.Name}' for method '{method.Name}': {ex.Message}",
                    ex);
            }
        }

        return coerced;
    }

    /// <summary>
    /// <paramref name="value" /> as a <paramref name="targetType" />: as it is when it already is one (or is null),
    /// else through the same JSON round-trip. A portable value decodes to a <see cref="JsonElement" />, for one, and
    /// becomes the declared type here. Throws what the round-trip throws when the value does not fit.
    /// </summary>
    internal static object? CoerceValue(object? value, Type targetType)
    {
        if (value is null || targetType.IsInstanceOfType(value))
            return value;
        var json = JsonSerializer.Serialize(value, Options);
        return JsonSerializer.Deserialize(json, targetType, Options);
    }
}
