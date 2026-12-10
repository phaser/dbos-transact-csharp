using Dbos.Transact.Json;

namespace Dbos.Transact.Tests.Json;

public sealed class DbosSerializersTests
{
    [Fact]
    public void Named_NoName_IsTheConfiguredSerializer()
    {
        // A value recorded without a serialization name was written by the configured serializer.
        Assert.Same(DbosPortableSerializer.Instance, DbosSerializers.Named(null, DbosPortableSerializer.Instance));
        Assert.Same(DbosJsonSerializer.Instance, DbosSerializers.Named(null, DbosJsonSerializer.Instance));
    }

    [Fact]
    public void Named_TheConfiguredName_IsTheConfiguredSerializer()
    {
        var configured = new NamedSerializer(DbosJsonSerializer.SerializerName);

        Assert.Same(configured, DbosSerializers.Named(DbosJsonSerializer.SerializerName, configured));
    }

    [Fact]
    public void Named_ABuiltInName_IsThatBuiltInSerializer()
    {
        // A portable row run by a csharp_stj executor is read and written portably, and the other way round.
        Assert.Same(
            DbosPortableSerializer.Instance,
            DbosSerializers.Named(DbosPortableSerializer.SerializerName, DbosJsonSerializer.Instance));
        Assert.Same(
            DbosJsonSerializer.Instance,
            DbosSerializers.Named(DbosJsonSerializer.SerializerName, DbosPortableSerializer.Instance));
    }

    [Fact]
    public void Named_AnUnknownName_IsNull()
    {
        Assert.Null(DbosSerializers.Named("py_pickle", DbosJsonSerializer.Instance));
    }

    // The claim's filter: exactly the names Named resolves, each once.
    [Fact]
    public void KnownNames_AreTheConfiguredNameAndTheBuiltInOnes()
    {
        var custom = new NamedSerializer("custom_codec");

        Assert.Equal(
            new[] { "custom_codec", DbosPortableSerializer.SerializerName, DbosJsonSerializer.SerializerName },
            DbosSerializers.KnownNames(custom));
        Assert.Equal(
            new[] { DbosJsonSerializer.SerializerName, DbosPortableSerializer.SerializerName },
            DbosSerializers.KnownNames(DbosJsonSerializer.Instance));
        Assert.All(DbosSerializers.KnownNames(custom), name => Assert.NotNull(DbosSerializers.Named(name, custom)));
        Assert.DoesNotContain("py_pickle", DbosSerializers.KnownNames(custom));
    }

    /// <summary>A custom serializer that reports a given name and serializes nothing.</summary>
    private sealed class NamedSerializer(string name) : IDbosSerializer
    {
        public string Name => name;
        public string? Serialize(object? value) => throw new NotSupportedException();
        public object? Deserialize(string? text) => throw new NotSupportedException();
        public string? SerializeException(Exception? exception) => throw new NotSupportedException();
        public Exception? DeserializeException(string? text) => throw new NotSupportedException();
    }
}
