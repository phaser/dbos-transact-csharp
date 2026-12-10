namespace Dbos.Transact.Json;

/// <summary>
/// Finds the serializer of a stored value by the serialization name recorded beside it: a workflow's inputs, output and
/// error carry the row's name, and each step result its own.
/// </summary>
internal static class DbosSerializers
{
    /// <summary>
    /// The serializer named <paramref name="name" />: <paramref name="configured" /> for its own name or for no name (a
    /// value recorded without one), else the built-in serializer of that name, else null.
    /// </summary>
    public static IDbosSerializer? Named(string? name, IDbosSerializer configured) =>
        name is null || name == configured.Name ? configured
        : name == DbosPortableSerializer.SerializerName ? DbosPortableSerializer.Instance
        : name == DbosJsonSerializer.SerializerName ? DbosJsonSerializer.Instance
        : null;
}
