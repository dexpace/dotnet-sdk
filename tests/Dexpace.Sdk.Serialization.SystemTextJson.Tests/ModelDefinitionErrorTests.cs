// Copyright (c) 2026 dexpace and Omar Aljarrah.
// Licensed under the MIT License. See LICENSE in the repository root for details.

using System.Buffers;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dexpace.Sdk.Core.Errors;
using Dexpace.Sdk.Core.Serialization;
using Xunit;

namespace Dexpace.Sdk.Serialization.SystemTextJson.Tests;

/// <summary>A source-generated record whose <c>[JsonExtensionData]</c> property is <c>init</c>-only, which STJ rejects at runtime (#161).</summary>
public sealed record WithInitExtensionData(string Id)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }
}

/// <summary>A source-generated record with colliding <c>[JsonPropertyName]</c> attributes, which STJ rejects at runtime (#161).</summary>
public sealed record WithDuplicatePropertyName(
    [property: JsonPropertyName("dup")] string First,
    [property: JsonPropertyName("dup")] string Second);

[JsonSerializable(typeof(WithInitExtensionData))]
[JsonSerializable(typeof(WithDuplicatePropertyName))]
internal sealed partial class ModelErrorContext : JsonSerializerContext;

/// <summary>
/// Regression tests for #161: model definition errors surfaced by System.Text.Json as <see cref="InvalidOperationException"/>
/// must be wrapped as <see cref="SerializationException"/> or <see cref="DeserializationException"/> across all five codec
/// methods, while <see cref="ObjectDisposedException"/> from a disposed caller stream still propagates unwrapped.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ModelDefinitionErrorTests
{
    private static SystemTextJsonSerde Serde() => new(ModelErrorContext.Default);

    // ---- [JsonExtensionData] with init-only setter across all 5 methods ----

    [Fact]
    public void Init_extension_data_Deserialize_span_wraps_InvalidOperationException()
    {
        var ex = Assert.Throws<DeserializationException>(
            () => Serde().Deserialize<WithInitExtensionData>("""{"Id":"1"}"""u8));

        Assert.Contains(nameof(WithInitExtensionData), ex.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(ex.InnerException);
    }

    [Fact]
    public void Init_extension_data_Deserialize_stream_wraps_InvalidOperationException()
    {
        using var stream = new MemoryStream("""{"Id":"1"}"""u8.ToArray());
        var ex = Assert.Throws<DeserializationException>(
            () => Serde().Deserialize<WithInitExtensionData>(stream));

        Assert.Contains(nameof(WithInitExtensionData), ex.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(ex.InnerException);
    }

    [Fact]
    public async Task Init_extension_data_DeserializeAsync_wraps_InvalidOperationException()
    {
        using var stream = new MemoryStream("""{"Id":"1"}"""u8.ToArray());
        var ex = await Assert.ThrowsAsync<DeserializationException>(
            () => Serde().DeserializeAsync<WithInitExtensionData>(stream, TestContext.Current.CancellationToken).AsTask());

        Assert.Contains(nameof(WithInitExtensionData), ex.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(ex.InnerException);
    }

    [Fact]
    public void Init_extension_data_Serialize_buffer_wraps_InvalidOperationException()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var ex = Assert.Throws<SerializationException>(
            () => Serde().Serialize(buffer, new WithInitExtensionData("1")));

        Assert.Contains(nameof(WithInitExtensionData), ex.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(ex.InnerException);
    }

    [Fact]
    public async Task Init_extension_data_SerializeAsync_wraps_InvalidOperationException()
    {
        using var stream = new MemoryStream();
        var ex = await Assert.ThrowsAsync<SerializationException>(
            () => Serde().SerializeAsync(stream, new WithInitExtensionData("1"), TestContext.Current.CancellationToken).AsTask());

        Assert.Contains(nameof(WithInitExtensionData), ex.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(ex.InnerException);
    }

    // ---- Duplicate [JsonPropertyName] across all 5 methods ----

    [Fact]
    public void Duplicate_property_name_Deserialize_span_wraps_InvalidOperationException()
    {
        var ex = Assert.Throws<DeserializationException>(
            () => Serde().Deserialize<WithDuplicatePropertyName>("""{"dup":"a"}"""u8));

        Assert.Contains(nameof(WithDuplicatePropertyName), ex.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(ex.InnerException);
    }

    [Fact]
    public void Duplicate_property_name_Deserialize_stream_wraps_InvalidOperationException()
    {
        using var stream = new MemoryStream("""{"dup":"a"}"""u8.ToArray());
        var ex = Assert.Throws<DeserializationException>(
            () => Serde().Deserialize<WithDuplicatePropertyName>(stream));

        Assert.Contains(nameof(WithDuplicatePropertyName), ex.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(ex.InnerException);
    }

    [Fact]
    public async Task Duplicate_property_name_DeserializeAsync_wraps_InvalidOperationException()
    {
        using var stream = new MemoryStream("""{"dup":"a"}"""u8.ToArray());
        var ex = await Assert.ThrowsAsync<DeserializationException>(
            () => Serde().DeserializeAsync<WithDuplicatePropertyName>(stream, TestContext.Current.CancellationToken).AsTask());

        Assert.Contains(nameof(WithDuplicatePropertyName), ex.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(ex.InnerException);
    }

    [Fact]
    public void Duplicate_property_name_Serialize_buffer_wraps_InvalidOperationException()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var ex = Assert.Throws<SerializationException>(
            () => Serde().Serialize(buffer, new WithDuplicatePropertyName("a", "b")));

        Assert.Contains(nameof(WithDuplicatePropertyName), ex.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(ex.InnerException);
    }

    [Fact]
    public async Task Duplicate_property_name_SerializeAsync_wraps_InvalidOperationException()
    {
        using var stream = new MemoryStream();
        var ex = await Assert.ThrowsAsync<SerializationException>(
            () => Serde().SerializeAsync(stream, new WithDuplicatePropertyName("a", "b"), TestContext.Current.CancellationToken).AsTask());

        Assert.Contains(nameof(WithDuplicatePropertyName), ex.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(ex.InnerException);
    }

    // ---- Fast-path Serialization-mode context on async SerializeAsync too ----

    [Fact]
    public async Task Fast_path_only_context_SerializeAsync_wraps_InvalidOperationException()
    {
        var serde = new SystemTextJsonSerde(TristateFastPathContext.Default);
        using var stream = new MemoryStream();

        var ex = await Assert.ThrowsAsync<SerializationException>(
            () => serde.SerializeAsync(stream, new WidgetPatch(default, 3, default), TestContext.Current.CancellationToken).AsTask());

        Assert.Contains(nameof(WidgetPatch), ex.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(ex.InnerException);
    }

    // ---- ObjectDisposedException must NOT be wrapped (derived from InvalidOperationException) ----

    [Fact]
    public void Disposed_stream_Deserialize_propagates_ObjectDisposedException_unwrapped()
    {
        var stream = new MemoryStream("""{"Name":"a","Size":1}"""u8.ToArray());
        stream.Dispose();

        Assert.Throws<ObjectDisposedException>(() => new SystemTextJsonSerde(TestJsonContext.Default).Deserialize<Widget>(stream));
    }

    [Fact]
    public async Task Disposed_stream_DeserializeAsync_propagates_ObjectDisposedException_unwrapped()
    {
        var stream = new MemoryStream("""{"Name":"a","Size":1}"""u8.ToArray());
        stream.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => new SystemTextJsonSerde(TestJsonContext.Default).DeserializeAsync<Widget>(stream, TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task Disposed_stream_SerializeAsync_propagates_ObjectDisposedException_unwrapped()
    {
        var stream = new MemoryStream();
        stream.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => new SystemTextJsonSerde(TestJsonContext.Default).SerializeAsync(stream, new Widget("a", 1), TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public void Disposed_buffer_writer_Serialize_propagates_ObjectDisposedException_unwrapped()
    {
        Assert.Throws<ObjectDisposedException>(
            () => new SystemTextJsonSerde(TestJsonContext.Default).Serialize(new DisposedBufferWriter(), new Widget("a", 1)));
    }

    [Fact]
    public void Converter_ObjectDisposedException_on_span_Deserialize_propagates_unwrapped()
    {
        var options = new JsonSerializerOptions { TypeInfoResolver = TestJsonContext.Default };
        options.Converters.Add(new ObjectDisposedWidgetConverter());
        var serde = new SystemTextJsonSerde(options);

        Assert.Throws<ObjectDisposedException>(() => serde.Deserialize<Widget>("""{"Name":"a","Size":1}"""u8));
    }

    [Fact]
    public void Unregistered_type_still_reports_missing_JsonTypeInfo_without_inner_exception()
    {
        var serde = new SystemTextJsonSerde(TestJsonContext.Default);
        var buffer = new ArrayBufferWriter<byte>();

        var serEx = Assert.Throws<SerializationException>(() => serde.Serialize(buffer, new UnregisteredModel("x")));
        Assert.Contains("No JsonTypeInfo is registered", serEx.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(UnregisteredModel), serEx.Message, StringComparison.Ordinal);
        Assert.Null(serEx.InnerException);

        var deserEx = Assert.Throws<DeserializationException>(() => serde.Deserialize<UnregisteredModel>("{}"u8));
        Assert.Contains("No JsonTypeInfo is registered", deserEx.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(UnregisteredModel), deserEx.Message, StringComparison.Ordinal);
        Assert.Null(deserEx.InnerException);
    }

    private sealed record UnregisteredModel(string Value);

    private sealed class DisposedBufferWriter : IBufferWriter<byte>
    {
        public void Advance(int count) => throw new ObjectDisposedException(nameof(DisposedBufferWriter));

        public Memory<byte> GetMemory(int sizeHint = 0) => throw new ObjectDisposedException(nameof(DisposedBufferWriter));

        public Span<byte> GetSpan(int sizeHint = 0) => throw new ObjectDisposedException(nameof(DisposedBufferWriter));
    }

    private sealed class ObjectDisposedWidgetConverter : JsonConverter<Widget>
    {
        public override Widget Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new ObjectDisposedException(nameof(ObjectDisposedWidgetConverter));

        public override void Write(Utf8JsonWriter writer, Widget value, JsonSerializerOptions options) =>
            throw new ObjectDisposedException(nameof(ObjectDisposedWidgetConverter));
    }
}
