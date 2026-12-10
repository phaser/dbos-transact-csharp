using System.Reflection;
using Dbos.Transact.Json;

namespace Dbos.Transact.Tests.Json;

public sealed class ArgumentCoercionTests
{
    // Target methods used as MethodInfo fixtures
    private static void MethodWithInt(int x) { }
    private static void MethodWithString(string s) { }
    private static void MethodWithRecord(CoercionTestPoint pt) { }
    private static void MethodWithNullable(int? n) { }
    private static void MethodWithNoParams() { }

    private static MethodInfo Method(string name) =>
        typeof(ArgumentCoercionTests).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!;

    [Fact]
    public void Coerce_CompatibleType_PassesThrough()
    {
        var result = ArgumentCoercion.Coerce(["hello"], Method(nameof(MethodWithString)));
        Assert.Equal("hello", result[0]);
    }

    [Fact]
    public void Coerce_NullArg_PassesThrough()
    {
        var result = ArgumentCoercion.Coerce([null], Method(nameof(MethodWithString)));
        Assert.Null(result[0]);
    }

    [Fact]
    public void Coerce_IncompatibleType_ConvertsViaJson()
    {
        // STJ JsonElement (from deserialized JSON) can be coerced to int
        var json = System.Text.Json.JsonSerializer.Deserialize<object>("42")!;
        var result = ArgumentCoercion.Coerce([json], Method(nameof(MethodWithInt)));
        Assert.Equal(42, result[0]);
    }

    [Fact]
    public void Coerce_AnonymousRecord_ToTypedRecord()
    {
        var json = System.Text.Json.JsonSerializer.Deserialize<object>("{\"X\":3,\"Y\":4}")!;
        var result = ArgumentCoercion.Coerce([json], Method(nameof(MethodWithRecord)));
        var pt = Assert.IsType<CoercionTestPoint>(result[0]);
        Assert.Equal(3, pt.X);
        Assert.Equal(4, pt.Y);
    }

    [Fact]
    public void Coerce_WrongArgCount_Throws()
    {
        var ex = Assert.Throws<ArgumentException>(
            () => ArgumentCoercion.Coerce([], Method(nameof(MethodWithInt))));
        Assert.Contains("Expected 1 argument(s) but got 0", ex.Message);
    }

    [Fact]
    public void Coerce_NoParams_EmptyArray_Succeeds()
    {
        var result = ArgumentCoercion.Coerce([], Method(nameof(MethodWithNoParams)));
        Assert.Empty(result);
    }

    [Fact]
    public void CoerceValue_AnInstanceOrNull_PassesThrough()
    {
        var point = new CoercionTestPoint(1, 2);

        Assert.Same(point, ArgumentCoercion.CoerceValue(point, typeof(CoercionTestPoint)));
        Assert.Null(ArgumentCoercion.CoerceValue(null, typeof(CoercionTestPoint)));
        Assert.Null(ArgumentCoercion.CoerceValue(null, typeof(string)));
        Assert.Null(ArgumentCoercion.CoerceValue(null, typeof(int?)));
    }

    // Reflection would invoke the method with 0 for a null int: a null is refused for a type that does not take it.
    [Theory]
    [InlineData(typeof(int))]
    [InlineData(typeof(bool))]
    [InlineData(typeof(Guid))]
    public void CoerceValue_NullForANonNullableValueType_Throws(Type valueType)
    {
        var ex = Assert.Throws<ArgumentException>(() => ArgumentCoercion.CoerceValue(null, valueType));
        Assert.Contains(valueType.Name, ex.Message);
    }

    [Fact]
    public void Coerce_NullForANonNullableValueParameter_ThrowsAndNamesTheArgument()
    {
        var ex = Assert.Throws<ArgumentException>(() => ArgumentCoercion.Coerce([null], Method(nameof(MethodWithInt))));
        Assert.Contains("argument 0 from 'null' to 'Int32'", ex.Message);
        Assert.IsType<ArgumentException>(ex.InnerException);
    }

    [Fact]
    public void Coerce_NullForANullableValueParameter_PassesThrough()
    {
        var result = ArgumentCoercion.Coerce([null], Method(nameof(MethodWithNullable)));
        Assert.Null(result[0]);
    }

    [Fact]
    public void CoerceValue_AJsonElement_BecomesTheTargetType()
    {
        // A step result or workflow output read with the portable serializer decodes to a JsonElement.
        var element = System.Text.Json.JsonSerializer.Deserialize<object>("42")!;

        Assert.Equal(42, ArgumentCoercion.CoerceValue(element, typeof(int)));
    }

    [Fact]
    public void CoerceValue_AValueThatDoesNotFit_Throws()
    {
        var element = System.Text.Json.JsonSerializer.Deserialize<object>("\"not a number\"")!;

        Assert.Throws<System.Text.Json.JsonException>(() => ArgumentCoercion.CoerceValue(element, typeof(int)));
    }

    internal sealed record CoercionTestPoint(int X, int Y);
}
